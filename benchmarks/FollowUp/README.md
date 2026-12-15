# 分代工作区定向探针

完整工作区的配对样本和测量条件见 [LayerPair](../LayerPair/README.md)。

`benchmarks/FollowUp` 是独立的 .NET 11 控制台探针，只通过 `ProjectReference` 引用 `FuFuReFS.Store`
（连带 `FuFuReFS`），没有其它依赖，也没有加入 `FuFuReFS.sln`。它复查四类后续问题：

1. **checkpoints**：分别执行 `mkdir`、改写一个文件、改名含 100 个文件的目录，记录 `Checkpoint` 耗时、
   `Incremental`、`ChangedPaths`、`JournalRecords`、回退原因，以及 hash 计数（`hashed` / `reused` /
   `scannedDirs`，仅新源码）。
2. **warm**：按可配节奏频繁发布，在同一个新头上比较 warm 池租用与直接 fork，记录 `FromWarmPool`、
   `ColdRents`、旧条目前移计数和延迟。
3. **merge**：三方合并规划，记录 ContentMerge / Conflict 条目数，并用 `Publish(..., rules)` 的规划结果复核。
4. **stream**：仅新源码编译；用 N MiB 输入做流式合并，验证超限拒绝与流式写出。

## 前置条件

- .NET 11 SDK。
- 一个已存在、专用的父目录；建议放在 ReFS / Dev Drive 上（才有块克隆和 USN 增量）。NTFS 也能跑，
  但 `Incremental` 通常为 false，会走全扫描回退。
- 父目录不能是驱动器根，也不能是含 `.git` 目录或 `FuFuReFS.sln` 的仓库根；这两类会被直接拒绝。
- 不要求管理员：只读取 USN 日志，日志不可用时回退到全扫描。

## 构建

```powershell
dotnet build benchmarks\FollowUp\FollowUp.csproj -c Release
```

工程不在解决方案里，必须显式指定 csproj。下面的运行命令统一用 `--no-build`，保证跑的是紧邻的上一次构建。

## 入口

```text
FollowUp <command> <parent> [options]
```

- 无参数或 `help` / `-h` / `--help`：打印用法，返回 0。
- 缺少 `<parent>`、父目录不存在、未知命令、未知选项、参数越界：抛异常并返回 1。
- 正常完成按检查结果折算退出码：全部通过 0，有失败 1。
- 每个命令都在 `<parent>` 下新建独占的 `ff-followup-<command>-<guid12>`，不会复用已有目录。
- 选项可写 `--name value` 或 `--name=value`；开关写 `--name` 即可。

## checkpoints

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- checkpoints D:\ff-followup
```

流程：

1. 在隔离目录中生成 `--files` 个确定性小文件和 `rename-100/` 下的 100 个文件。
2. `SnapshotStore.Initialize("main", source)` 建立基线，再 fork 一个工作区。
3. 先做一次**不计时**的基线检查点，把首次全量索引成本移出测量（只写 `info,baseline` 行）。
4. 按 `--checks` 给出的顺序执行：
   - `mkdir`：创建空目录 `scenario-mkdir`；
   - `modify`：改写 `d000/f000000.txt`；
   - `rename`：把 `rename-100` 改名为 `renamed-100`。
5. 只计时 `Workspace.Checkpoint()`；SHA-256 校验不计入 `ms`（`rename` 的目录摘要在移动前后各算一次）。

选项：

| 选项 | 含义 | 默认 |
| --- | --- | --- |
| `--files N` | 基础文件数（1..1,000,000；300000 可用但很重） | 200 |
| `--checks LIST` | `mkdir,modify,rename` 的非空子集，按给定顺序执行 | 三个都做 |
| `--full-verify` | 每个检查点后逐文件比对工作区与代 | 关 |
| `--keep` | 保留隔离目录 | 关 |

输出行（`count` 是 `Checkpoint.ChangedPaths`，`ms` 只含 `Checkpoint` 调用，不含校验）：

```text
checkpoints,checkpoint,mkdir,true,<ms>,<changed>,incremental=<bool>;journalRecords=<n>;hashed=<n>;reused=<n>;scannedDirs=<n>;fallback=<reason|->;generation=<id>;verify=ok
```

- `incremental` / `journalRecords` / `fallback` 直接来自返回的 `Checkpoint`。目录新建或改名可能触发拓扑回退，
  `incremental=false` 是**被记录的事实**，不是基准失败。
- `hashed` 是本次实际计算 SHA-256 的文件数，`reused` 是沿用旧哈希的未变文件数，`scannedDirs` 是重扫的目录数；
  这三个字段只在引用含 `StreamingMerge.cs` 的新源码时出现（见下文 `STREAM_MERGE`）。
- 校验项：`mkdir` 看新代与目录条目；`modify` 看该文件 manifest、磁盘、代内内容；`rename` 看改名前后目录摘要一致、
  新目录下 100 个文件的 manifest 与磁盘、另抽查 3 个文件的代内内容；`--full-verify` 额外逐文件读取工作区和代。
  失败项写入 `detail` 的 `verify=`，不影响 `ms`。

## warm

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- warm D:\ff-followup
```

每轮 `round`（`r0`、`r1`…）：

1. 从当前 `main` 头 fork 一个发布工作区，改写一个文件并 `Checkpoint`。
2. 以旧头作为期望值 `Publish`，使 `main` 前进（这就是“频繁发布”）。
3. 在**同一个新头**上先做一次直接 fork 租用（`WarmPoolOptions.Enabled=false` 且 `preferWarm:false`），
   作为冷租用基线。
4. 若 `round % --warm-every == 0` 且容量大于 0，先 `WarmAsync(capacity)` 并单独计时（`warm-build` 行）；
   其它轮次不显式预热，只靠租用后池内自行安排的有界后台补充。
5. 再在同一头上做 warm 池租用，记录 `fromWarm`、`ColdRents`、`Adopted`、`Built`、`Evicted`、`Ready`、
   `QueueRejected` 和延迟。
6. 抽样校验后立即 `Destroy` 租用目录，避免多轮累积整棵树。

发布后，当前版会在 `AdvanceRatio`（默认 0.2）范围内按差异更新空闲目录，记录 `advanced` 和 `advanceFailed`。超出比例、验证失败或复制失败时丢弃该目录。租用时若只剩旧条目，且有空闲构建槽，可以当场前移一个条目。租用耗时包含这次前移。旧版 `e31ecff` 会直接淘汰旧条目。

`avgWarmMs` 只统计命中，`avgWarmColdMs` 只统计回退。比较用户等待时间时，取 `phase=rent` 且 `item` 以 `warm-` 开头的全部行，对 `ms` 求均值。显式预热成本另见 `warm-build`。

选项：

| 选项 | 含义 | 默认 |
| --- | --- | --- |
| `--files N` | 基础文件数（1..1,000,000；300000 可用但很重） | 200 |
| `--publishes N` | 发布轮数（1..1000） | 6 |
| `--rents-per-publish N` | 每次发布后的租用次数（1..16） | 1 |
| `--interval-ms N` | 发布节奏（0..60000）：以第 0 轮检查点结束为基准，第 `round` 轮等到 `round × N` ms 再发布；0 不节流，6000 即每分钟 10 次 | 0 |
| `--warm-every N` | 每 N 轮显式预热一次（1..1000） | 2 |
| `--warm-capacity N` | 预热条目数（0..16，0 关闭预制） | 1 |
| `--warm-concurrency N` | 单池并发构建数（1..8） | 1 |
| `--queue-limit N` | 预热请求排队上限（0..64） | 4 |
| `--verify-files N` | 每次租用后抽样的文件数（0..100，0 只跳过抽样） | 3 |
| `--keep` | 保留隔离目录 | 关 |

输出：

- `warm,info,build` / `warm,info,volume` / `warm,info,seed`：程序集与卷信息、种子摘要。
- `warm,publish,rR`：正常是 time 行（`ok` 为空），`detail` 含 `head`、`startMs`、`checkpointChanged`、
  `incremental`、`journalRecords`；发布失败会写成 `ok=false` 并中断后续轮次。
- `warm,rent,direct-rR-N`：直接 fork 租用，`count` 为 1。
- `warm,warm-build,rR-N`：显式 `WarmAsync`，`ok` 是请求被接受（`Completed`），`count` 是本次新建条目数；
  容量已满时新建 0 仍算成功，队列满会给出 `skipped=true;reason=...`。容量为 0 时只写 `info` 行。
- `warm,rent,warm-rR-N`：warm 池租用，`count` 为 1，`detail` 含 `fromWarm` 等池计数。
- `warm,info,summary` + `warm,check,counters` + `warm,check,head`：汇总 `publishes`、`rentsPerPublish`、
  `totalRents`、`warmAdopted`、`warmCold`、`coldRatio`、`counterCold`、`counterAdopted`、`intervalMs`、
  `built`、`evicted`、`queueRejected`、`directRents`、`avgWarmMs` / `p50WarmMs`、`avgWarmColdMs` /
  `p50WarmColdMs`、`avgDirectMs` / `p50DirectMs`、`head`；新源码还会带 `advanced` / `advanceFailed`。
- 检查项：每次租用的 `Base` 必须等于当时的头；抽样文件在磁盘和代内都匹配 manifest 的 SHA-256；warm 池
  `ColdRents` 不得倒退；`counters` 要求实际租用数等于 `publishes × rents-per-publish`、`Adopted`/`ColdRents`
  与逐次 `fromWarm` 汇总一致、direct 池 `ColdRents` 等于直接租用次数；`head` 要求分支头停留在最后一轮发布结果。

6000 ms 节奏（每分钟 10 次发布）示例：

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- warm D:\ff-followup `
  --publishes 10 --rents-per-publish 1 --interval-ms 6000
```

大文件树示例（每个直接租用和每个预热条目都会复制整棵工作区，磁盘与耗时都很重，只在专用 ReFS 目录显式启用）：

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- warm D:\ff-followup `
  --files 300000 --publishes 3 --rents-per-publish 1 --warm-every 2 --warm-capacity 1
```

## merge

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- merge D:\ff-followup
```

固定的小型三方场景（不受 `--files` 影响，除 `--keep` 外不接受其它选项）：

| 路径 | base | ours | theirs | 预期策略 |
| --- | --- | --- | --- | --- |
| `auto/merge-a.txt` | base | ours | theirs | `ContentMerge`（规则 `auto/**`） |
| `auto/merge-b.txt` | base | ours | theirs | `ContentMerge`（规则 `auto/**`） |
| `manual/conflict-modify.txt` | base | ours | theirs | `Conflict` |
| `manual/conflict-delete.txt` | base | 删除 | 修改 | `Conflict` |
| `same/same.txt` | base | 相同新内容 | 相同新内容 | `Ours`（两侧一致） |
| `ours-only.txt` | base | ours | 未改 | `Ours` |
| `theirs-only.txt` | base | 未改 | theirs | `Theirs` |

流程：

1. 初始化 `merge/main`，从同一基线 fork 出 ours 和 theirs，各自修改后 Checkpoint（耗时只写 `info` 行）。
2. 正常发布 theirs，使头前进。
3. `PlanMerge(baseline, ours, theirs, rules)` 规划，统计 ContentMerge 与 Conflict 条目数。
4. 对两个 ContentMerge 路径执行 `MergeRules.MergeContent`，校验结果等于本地按 `base|ours|theirs` 顺序的合成，
   并记录聚合 SHA-256（新源码走流式 API，旧源码走内存 `MergeInput`/`MergeOutput`）。
5. 再用基于旧基线的工作区 `Publish(ours, "merge/main", 新头, rules)`：因为有 Conflict，发布必须失败，
   返回的 `Plan` 计数要与第 3 步一致，分支头不得变化。

输出行：

- `merge,info,build` / `merge,info,volume` / `merge,info,ours-checkpoint` / `merge,info,theirs-checkpoint`。
- `merge,publish,theirs`：theirs 发布结果。
- `merge,merge-plan,plan`：`count` 是全部规划条目数，`detail` 含 `contentMerge`、`conflict`、`conflictCount`、
  `changes`、`entries`、`hasConflicts`、`mergedSha256`、`verify`。
- `merge,count,contentmerge-count`（期望 2）、`merge,count,conflict-count`（期望 2）。
- `merge,merge-publish,plan`：发布路径上的规划计数与 `published`。

## stream

只在新源码下存在（源码根含 `FuFuReFS.Store/StreamingMerge.cs`，即定义了 `STREAM_MERGE`）；对 e31ecff 构建时
没有该子命令。1 MiB 与 100 MiB 必须**分别在独立进程**中运行：峰值工作集和分配字节是进程级读数。

```powershell
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- stream D:\ff-followup --mib 1 > stream-1.csv
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- stream D:\ff-followup --mib 100 > stream-100.csv
```

流程：

1. 生成三份 `--mib` MiB 输入（`master` 的 `sample.txt`，以及 fork 出的 `a`、`b` 各自改写后的同路径文件）。
2. 用 `**` → `ContentMerge` 的规则和流式合并器发布 `a`：先把 `MaxContentBytes` 设为 `mib MiB - 1`，
   输入超限应被拒绝（该路径降级为 Conflict，合并器一次都不调用）。
3. 上限加 1 后重跑：合并器应只调用一次，输出与源文件 SHA-256 相等；同时记录进程峰值工作集、
   发布前工作集与本次发布的分配字节。

选项：`--mib N`（1..1024，默认 1）、`--keep`。

输出只有两行，没有 `info,build` / `info,volume`，CSV 与构建的对应关系要自己记录：

- `stream,publish,over-limit,<ok>,<ms>,,`（无 count、无 detail，尾部字段为空）。
- `stream,publish,streamed,<ok>,<ms>,<mib>,eachMiB=...;processPeakBytes=...;beforePublishBytes=...;publishAllocatedBytes=...`。

## 输出约定

CSV 表头固定：

```text
command,phase,item,ok,ms,count,detail
```

- `ok` 为空表示 info 行或只计时不判定成败的行（如 `warm,publish`），不计入退出码；`true` / `false` 才计入。
- `ms` 是该行的定向操作耗时（三位小数），不含校验和后处理。
- `count` 随命令变化：检查点为 `ChangedPaths`，租用为 1，预热构建为新建条目数，merge 为条目数，stream 为 MiB。
- `detail` 是分号分隔的键值对，值里的逗号会被 CSV 转义。
- stderr 打印 `followup: all N checks passed` 或失败数；自动化请以退出码为准。

```powershell
Import-Csv current-checkpoints.csv |
  Where-Object { $_.phase -in 'checkpoint','count','info' } |
  Format-Table command,phase,item,ok,ms,count,detail -Wrap
```

## 隔离目录、校验与清理

- 每个命令只操作 `<parent>/ff-followup-<command>-<guid12>` 子树，不会触碰 `<parent>` 之外的内容
  （仍不要把父目录指向重要数据）。
- 种子内容固定，`info,seed` 行给出基础文件树的 SHA-256 摘要。
- 校验统一用 SHA-256：manifest 记录、磁盘文件、代内内容、抽样文件和改名目录的 100 个文件。
- 正常结束递归删除隔离目录（先清除只读属性，最多重试 10 次）；传 `--keep` 或中途抛异常时保留目录，
  并把路径打到 stderr，需要手工清理。

## 对照 e31ecff 旧源码

`FollowUp.csproj` 用 `FuFuReFSSourceRoot` 决定引用哪套 `src`：

- 默认是本工作树的 `..\..\src`；
- 覆写值是包含 `FuFuReFS.Store` 的 `src` 目录（建议绝对路径）；
- 引用 `FuFuReFS.Store.csproj`，它会继续使用同一份 `FuFuReFS.csproj`；
- 当 `$(FuFuReFSSourceRoot)\FuFuReFS.Store\StreamingMerge.cs` 存在时定义 `STREAM_MERGE`，它决定
  `stream` 子命令、`hashed/reused/scannedDirs` 和 `advanced/advanceFailed` 是否参与编译。

先为 e31ecff 建独立 worktree（不要在当前工作树切提交）：

```powershell
$baseline = Join-Path (Split-Path -Parent (Get-Location).Path) 'FuFuReFS-e31ecff'
git worktree add --detach $baseline e31ecff
$baselineSrc = Join-Path $baseline 'src'
dotnet msbuild benchmarks\FollowUp\FollowUp.csproj -getProperty:FuFuReFSSourceRoot
dotnet msbuild benchmarks\FollowUp\FollowUp.csproj -getProperty:FuFuReFSSourceRoot "-p:FuFuReFSSourceRoot=$baselineSrc"
```

两次构建共用 `bin/` / `obj/`，必须**构建 → 运行 → 保存 CSV** 串行执行；`--no-build` 只保证跑紧邻的上一次构建。

```powershell
# 当前源码
dotnet build benchmarks\FollowUp\FollowUp.csproj -c Release
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- checkpoints D:\ff-followup > current-checkpoints.csv
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- warm D:\ff-followup > current-warm.csv
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- merge D:\ff-followup > current-merge.csv

# e31ecff 旧源码
dotnet build benchmarks\FollowUp\FollowUp.csproj -c Release "-p:FuFuReFSSourceRoot=$baselineSrc"
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- checkpoints D:\ff-followup > e31ecff-checkpoints.csv
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- warm D:\ff-followup > e31ecff-warm.csv
dotnet run --project benchmarks\FollowUp\FollowUp.csproj -c Release --no-build -- merge D:\ff-followup > e31ecff-merge.csv
```

注意：

- 旧源码没有 `stream` 子命令，传入会按未知命令失败；这是编译期差异，不是运行失败。
- 旧源码的 `checkpoint` `detail` 无 `hashed/reused/scannedDirs`，warm 汇总无 `advanced/advanceFailed`，
  merge 走内存 `MergeInput`/`MergeOutput`。字段缺失属于源码差异，比较时按同名字段对齐。
- `checkpoints` / `warm` / `merge` 每次运行都有 `info,build`（程序集路径、构建时间、版本、.NET/OS/CPU 数）与
  `info,volume`（文件系统、块克隆能力、簇大小），对比前先确认两行一致；`stream` 没有这两行。
- 旧 worktree 的 `obj/` 会被这次构建写入；worktree 本身可随时删除。
- 关键对比字段：checkpoints 看 `incremental` / `journalRecords` / `hashed` / `reused` / `ms`；warm 看
  `coldRatio` / `avgWarmMs` / `avgDirectMs` / `counterCold` / `advanced`；merge 看两个 `count` 行是否保持 2/2。

## 工程结构

| 文件 | 内容 |
| --- | --- |
| `FollowUp.csproj` | net11.0 控制台，`ProjectReference` 支持 `FuFuReFSSourceRoot` 覆写与 `STREAM_MERGE` 开关 |
| `Program.cs` | 命令分发、用法和退出码 |
| `Support.cs` | CSV 报告、选项解析、隔离目录、种子数据、SHA-256 校验、构建/卷信息 |
| `CheckpointScenarios.cs` | `checkpoints` 命令 |
| `WarmRentScenarios.cs` | `warm` 命令 |
| `MergeScenarios.cs` | `merge` 命令 |
| `StreamScenario.cs` | `stream` 命令（`STREAM_MERGE`） |
| `README.md` | 本文件 |

## 限制

- 只做单次采样，没有重复、方差、置信区间或机器校准；它不是压测工具，只适合同机同配置的相对观察。
- `Incremental`、`JournalRecords`、回退原因和 hash 计数量依赖卷类型、USN 状态、权限和写入时序，不同卷不可直接比较。
- WarmPool 的后台补充、自前移、发布与租用可能互相重叠，延迟含这类真实噪声；轮次之间不可当作严格 microbenchmark。
- 大 `--files`（如 300000）与大 `--mib` 都很重：源、代、工作区和预热条目都会占用大量空间与 I/O。
- `merge` 是固定小树，只验证规划计数与内容合并结果，不验证解决冲突后的发布。
- 异常中断或 `--keep` 留下的 `ff-followup-*` 目录需要手工删除。检查项返回失败但正常走完清理时，现场可能已经删除。
- 本工程只用于开发期自查，不应把它的数字当作发布结论。
