# Fork 参数矩阵与候选独立验证

`benchmarks/ForkMatrix` 是独立的 .NET 11 控制台小工具，只通过 `ProjectReference` 引用
`FuFuReFS.Store`（连带 `FuFuReFS`），没有第三方依赖，也不在 `FuFuReFS.sln` 内。它把
`Store.Fork` 与 `Workspace.Checkpoint` 的并行度候选做成小规模矩阵，按计时选出候选，
再用全新的来源目录和全新的 Store 独立验证该候选。

只使用当前工作树已有的公开 API：`SnapshotStore.Open` / `Initialize` / `Fork` /
`Manifest` / `OpenRead`、`Workspace.Checkpoint` / `Destroy`、
`StoreOptions.CloneOptions.MaxParallelism` 和 `ReFS.Probe` / `ReFS.CaptureManifest`。
不依赖任何新调优 API，也不修改库、防护、刷盘、摘要或时间戳语义。

## 前置条件

- .NET 11 SDK 与 .NET 11 运行时。
- 父目录必须已存在，位于支持块克隆的 ReFS 卷上；程序在开始前用 `ReFS.Probe` 检查，
  不满足时抛出 `NotSupportedException`，不会写入任何文件。
- 父目录不能是驱动器根，也不能是含 `.git` 目录或 `FuFuReFS.sln` 的仓库根。
- 每次运行在父目录下新建独占的 `ff-forkmatrix-<guid12>`；不需要管理员权限。

## 构建

工程不在解决方案里，需要显式指定项目。要求 0 错误、0 警告。

```powershell
dotnet build benchmarks\ForkMatrix\ForkMatrix.csproj -c Release -warnaserror
```

需要把构建输出与仓库 `bin/` / `obj/` 分开时，可加独立的 artifacts 目录：

```powershell
dotnet build benchmarks\ForkMatrix\ForkMatrix.csproj -c Release -warnaserror --artifacts-path artifacts\forkmatrix
```

## 入口

```text
ForkMatrix <parent> [options]
```

- 无参数或 `help` / `-h` / `--help`：打印用法，返回 0。
- 缺少 `<parent>`、父目录不存在、参数越界、未知选项、父目录不是 ReFS：抛出异常并返回 1。
- 选项可写 `--name value` 或 `--name=value`；开关写 `--name` 即可。
- 正常完成按检查结果折算退出码：所有矩阵试验与独立验证通过为 0，否则为 1。

## 选项（默认值刻意压低）

| 选项 | 含义 | 默认 | 范围 |
| --- | --- | --- | --- |
| `--concurrency LIST` | 候选并发度（写入每次试验的 `CloneOptions.MaxParallelism`） | `1,2,4` | 每项 1..64，逗号分隔、不重复 |
| `--shapes LIST` | 参与矩阵的树形状子集 | `flat,wide,deep` | 已知形状、逗号分隔、不重复 |
| `--repeats N` | 每个“形状 × 并发度”的计时重复数 | `1` | 1..20 |
| `--files N` | 每棵树的普通文件数 | `64` | 1..20000 |
| `--bytes N` | 每个文件的字节数 | `1024` | 1..1048576 |
| `--keep` | 完成后保留隔离目录供检查 | 关 | — |

安全上限：单棵树 `--files * --bytes` 不得超过 1,073,741,824 字节（1 GiB）。默认矩阵为
3 个并发度 × 3 种形状 × 1 次重复，加 1 次预热和 3 次独立验证，每棵树 64 个 1 KiB
文件，只用于冒烟与相对观察。放大参数前请确认父目录所在卷的剩余空间和独占性。

## 树形状

文件路径与内容都由程序确定性生成，不读取外部输入；不同形状只有目录布局不同。

| 形状 | 相对路径 |
| --- | --- |
| `flat` | 根目录直接放文件：`f000000.dat`、`f000001.dat` … |
| `wide` | 每目录 10 个文件：`d000\f000000.dat` … `d006\f000063.dat` |
| `deep` | 3 层目录，层内分别按 3 / 4 / 5 循环：`a0\b0\c0\f000000.dat` 等 |

文件内容由形状、文件序号、版本（基线 0 / 修改 1）和 `--bytes` 确定；即使
`--bytes 1`，版本 0 与版本 1 的首字节也不同。基线文件 mtime 固定为
2025-01-01T00:00:00Z。

## 运行流程

1. **预热**：用请求中最大的并发度、`shapes[0]`、`min(files,16)` 个文件、`min(bytes,64)` 字节跑
   一棵很小的树，记录 `warmup` 行。它只用于预热 JIT 与卷路径，不参与候选评分；验证失败同样计入检查失败。
2. **计时矩阵**：先为每个形状各生成一份来源树，再按 `repeat = 1..repeats`、`shape`、`concurrency`
   顺序运行。偶数次重复时把并发度顺序反过来，减少固定顺序带来的偏差。每次试验：
   - 为每个候选新建自己的 Store（`MaxParallelism = concurrency`），
     调用 `Initialize("main", source)` 建立基线。来源生成与建库不计时。
   - **计时 `store.Fork("main", workspace)`**，得到 `fork_ms`。
   - 校验分叉树、基线代清单与磁盘一致。
   - 均匀选取 `max(1, files / 4)` 个文件改写为版本 1（不改目录结构，不加删文件）。
   - **计时 `workspace.Checkpoint()`**，得到 `checkpoint_ms`；`total_ms = fork_ms + checkpoint_ms`。
   - 校验改动数、代与工作区状态、整树磁盘内容、新代清单与实际存储内容。
   - 计时 `workspace.Destroy()`，得到 `destroy_ms`（单独记录，不计入 `total_ms` 与评分）。
3. **评分与选择**：对每个并发度，先对每个形状取 `repeats` 次 `total_ms` 的中位数，再对各形状的
   中位数求和得到分数。任一试验验证失败则整个候选作废；有效候选中取分数最小者，分数完全相同时
   按 `--concurrency` 的输入顺序取先出现者。输出 `score` 行（每个候选）与 `selected` 行（胜出者）。
4. **独立验证候选**：对胜出的并发度，每个形状新建全新的来源树、Store 与工作区（不使用矩阵中的
   任何目录或代），重跑：
   - Fork 后校验整树基线与初始代（磁盘逐文件、代内逐文件 `OpenRead`、清单计数与根摘要）。
   - 把所有文件改写为版本 1 后 Checkpoint，要求 `ChangedPaths == files`；再次校验整树磁盘内容、
     清单计数、清单根摘要与磁盘全树一致，并通过 `OpenRead` 读回每个文件核对字节。
   - 结果输出为 `verify` 行；任何一项失败使退出码为 1。

计时不包含校验、来源建树、`Initialize`、score 汇总与清理；预热单独一行，不计入候选分数。测试期间禁止
其他并发写者修改工作区；程序本身串行执行各个试验。

## 输出

stdout 为固定表头 CSV（`CultureInfo.InvariantCulture`，耗时保留 3 位小数）：

```text
phase,shape,concurrency,repeat,files,bytes,fork_ms,checkpoint_ms,total_ms,destroy_ms,changed,verified,detail
```

| `phase` | 含义 |
| --- | --- |
| `info` | 运行时、OS、CPU 数、文件系统、簇大小、块克隆、Dev Drive、sandbox 路径与本次参数 |
| `warmup` | 评分外的预热小树；`detail` 以 `excludedFromScore;` 开头，其余字段含义同 `trial` |
| `trial` | 一次计时矩阵试验；`changed` 是 `Checkpoint.ChangedPaths` |
| `score` | 一个并发度候选的分数；`shape=all`，`repeat` 为配置的重复数，`total_ms` 为分数 |
| `selected` | 胜出的并发度；`total_ms` 为胜出分数，`detail` 列出规则与候选列表 |
| `verify` | 胜出并发度的独立验证；`changed` 应为 `files` |

`detail` 为分号分隔的键值对，CSV 中带逗号或引号的字段会按标准规则转义：

- 试验/验证：`incremental=<bool>;fallback=<reason|->;journal=<n>;hashed=<n>;reused=<n>;scannedDirs=<n>`；
  独立验证额外带 `;edits=all`；有校验失败时追加 `;errors=<失败项用 | 分隔>`。
- 评分行：`shapeMedians=flat:<ms>|wide:<ms>|...;trials=<n>;failed=<n>;rule=sumOfShapeMedians`。
- 选中行：`rule=minSumOfShapeMedians;scoreMs=<ms>;candidates=<...>;repeats=<n>`。

stderr 打印总结，例如 `forkmatrix: all 13 checks passed (selected concurrency 2)` 或失败数量。
`Incremental` 与回退原因是被记录的观测事实：非增量、扫描回退本身不算失败，校验以内容、改动数、
清单与存储一致性为准。

## 隔离目录、校验与清理

- 程序只操作 `<parent>\ff-forkmatrix-<guid12>` 子树；父目录本身的检查在创建前完成。
- 每个试验与独立验证使用自己的 `trial-*` / `verify-*` 来源、Store 与工作区，结束后立即删除该试验的 Store；
  全部试验结束后删除整个隔离目录（先清除只读属性，最多重试 10 次）。检查项失败但正常跑完也会删除现场。
- 只有抛出的异常逃逸或显式 `--keep` 才保留隔离目录，并把路径打到 stderr。检查失败需要现场时加 `--keep`。
- 校验使用独立的确定性期望字节，不复用工作区或 Store 中的摘要作为期望：逐文件读取磁盘、逐文件
  `OpenRead`（独立验证全部文件；矩阵试验读改动文件）、核对 `Manifest` 的 `FileCount` / `LogicalBytes` /
  `DirectoryCount` / `LinkCount` / `RootHash`，并把 Store 清单根摘要与 `ReFS.CaptureManifest(root, true)`
  的磁盘全树摘要对比。

## 限制

- 默认规模只适合冒烟；单次重复（`--repeats 1`）容易受缓存、GC、杀毒与调度噪声影响。需要可靠参数
  选择时请显式增加 `--repeats`（如 3 或 5）和 `--files` / `--bytes`，并保留原始 CSV 与环境。
- 只调 `StoreOptions.CloneOptions.MaxParallelism` 这一个现有可调项；没有新的分批调度或句柄 API 可调，
  不要把这个工具的结论外推到尚未实现的新路径。
- 只测 `Fork` 与首次 `Checkpoint` 的并行度影响，不测 `Publish`、GC、预热池、延迟分叉、合并或大文件
  分块。`destroy_ms` 仅为参考，不参与评分。
- 计时边界只包含 `Fork` 与 `Checkpoint` 调用本身；不含来源生成、`Initialize`、校验、清理和进程启动。
- 独立验证修改全部文件，因此与矩阵试验（修改四分之一文件）的工作量不同，只用于验证该候选的
  正确性与基本计时，不用来替代矩阵样本。
- 校验会多次完整读取磁盘与代内文件（含 `ReFS.CaptureManifest(root, true)`），大参数下校验成本显著，
  且这些读取不计入耗时。
- 结果只适合同机同配置的相对观察；本工具不是压测或发布结论来源，也不覆盖取消、权限失败、并发写者或
  卷配额限制。

## 工程结构

| 文件 | 内容 |
| --- | --- |
| `ForkMatrix.csproj` | net11.0 控制台，`ProjectReference` 引用 `FuFuReFS.Store`，警告视为错误 |
| `Program.cs` | 入口、用法与退出码 |
| `Matrix.cs` | 预热、计时矩阵、评分选择、独立验证 |
| `Support.cs` | 选项解析、隔离目录、确定性数据生成、校验、CSV 报告 |
| `README.md` | 本文件 |
