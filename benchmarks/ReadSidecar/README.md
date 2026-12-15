# 可丢弃只读旁路索引（E · 小样本验证）

针对 [后续调优规划](../../docs/design/performance-next.md) E 项第一点：在真实 v2 库上生成一份**可丢弃的只读辅助索引**，独立校验、临时写入后原子改名，损坏、过期或截断即丢弃并回退 v2；比较新进程首读、目录分页、少量路径查询、同进程重复读，以及构建成本的摊销次数，判断是否值得进入生产化。E 项第二点（热点小文件 Pack）由 [SmallFilePack](../SmallFilePack/README.md) 覆盖，本轮未重跑。

## 复现

在仓库根目录用 PowerShell 7 运行，需要本地 .NET 8 运行时、支持 net8.0 的 SDK、R 盘 ReFS。程序只新建 `R:\readsidecar06-<guid>`，在 `finally` 中删除；不修改仓库外文件，不接入生产 `SnapshotStore`。重新运行时请换输出目录以保留原始表。

```powershell
dotnet build benchmarks/ReadSidecar -c Release --artifacts-path artifacts/next06/readsidecar -p:NuGetAudit=false
dotnet artifacts/next06/readsidecar/bin/ReadSidecar/release/ReadSidecar.dll run artifacts/next06/readsidecar/run4
# 更小的定位样本（20 目录 × 10 文件）：在上一行末尾加 --smoke
```

本轮记录的表来自固定提交 `06ca976` 的源码快照（工作树 `src/` 同时被其他会话修改，故按 `StoreSource` 固定）：

```powershell
$out = "$PWD\artifacts\next06\readsidecar\base"
git archive --format=zip --output="$out\base.zip" 06ca976 src/FuFuReFS src/FuFuReFS.Store
Expand-Archive "$out\base.zip" "$out\src" -Force
dotnet build benchmarks/ReadSidecar -c Release --artifacts-path artifacts/next06/readsidecar/base-build `
  -p:NuGetAudit=false -p:StoreSource="$out\src\src"
dotnet artifacts/next06/readsidecar/base-build/bin/ReadSidecar/release/ReadSidecar.dll run artifacts/next06/readsidecar/base-run
```

输出目录写 `env.json`、`build.csv`、`cold.csv`、`diag.csv`、`amortization.csv`、`verify.csv`、`raw.jsonl`，同内容逐行打印到 stdout。[本轮记录](results/2026-12-15/)是该固定快照一次运行的表格与原始 JSONL；前面用工作树 `src` 构建的两次运行（`run2`/`run3`）与它中位数互差约 10% 以内，结果一致。本轮期间本机有其他会话并行工作，固定快照首次运行在 `encode`/`verify` 阶段出现离群（315/451 ms），已重测，记录表为复测结果。

## 实验装置

- **夹具**：`source` 下 100 个目录（`d000`–`d099`）各 10 个 11–14 字节文件，另有 `d000\nested\deep.txt`；共 101 个目录、1,103 条目。`store` 由 `Initialize("main", source)` 建首代 `gen0`，`Attach` 后改 `d050` 的 10 个文件得 `gen1`，再改 `d050\f1` 并新增 `d050\new.txt` 得 `gen2`，两代都发布到 `main`。目标代 `gen2` 的存储父链为 `gen2→gen1→gen0`（深度 3，`gen0` 承载 1,103 条完整条目，`gen1`/`gen2` 是小增量）。索引只为 `gen2` 构建，放在库目录**旁边**的 `sidecar\`，不进入 `SnapshotStore`。
- **进程角色**：`run` 建夹具并派生子进程；`build` 在独立进程构建一份索引；`worker` 在**新进程**里做一次读。进程启动与 `SnapshotStore.Open` 都在计时之外；计时区间从 `store.Head("main")` 开始，包含完整读取与关闭。
  - `v2`：`OpenRead`（或 `Manifest`）→ 读文件 / 取条目；`full` 另计 `RootHash`（`root_hash_ms`）。
  - `sidecar`：`SidecarIndex.TryOpen`（读根记录、平台/大小写/格式/策略/代/链摘要与 `data.reclaimed` 校验）→ 定位页 → 读并校验页 SHA-256 → 按 owner 定位 `generations/<owner>/files/...` 读内容。每次调用都重新打开并校验，不跨调用信任内存状态。
  - `sidecar_walk`：同一次查找再逐级确认祖先目录条目存在（本样本 3 页）。
  - `head`：只做 `store.Head`，用于观察新进程固定成本。
- **两条序列**（各 3 个样本，`sample=1` 逆序，`cold.csv` 记录 `order`，逐次值见 `raw.jsonl`）：
  - `cold`：进程内第一次读库，含 .NET 首次 JIT / JSON 元数据 / Brotli 预热。
  - `warm`：同进程先 `Manifest(head)`（预热 v2 装载路径但**不**填充读缓存），sidecar 侧先打开并读一次；计时调用仍是一次全新的完整装载与校验，只有 JIT、序列化元数据与系统缓存是热的。
- **重复读**：冷调用之后在同一进程再执行 5 次（`full` 3 次），报告其中位数（`repeat_median_ms`）。sidecar 侧每次重新打开、重新校验链与页；`cached_repeat_median_ms` 复用已解码的根记录与页（进程内信任），对应 v2 自己的读缓存命中。
- **校验**：内容按 `ExportJsonLines` 记录的 SHA-256 与长度核对；列表按名称集合核对；`full` 逐条核对条目（侧路索引不含 `FileId`，两侧都去掉该字段比较）；不一致即子进程失败退出。构建后另用新实例重开并 `Scan()` 全量比对（`verify_ms`）。

## 索引格式（v1 原型）

```
file  = [32B 根的 SHA-256][4B 根体长度][根体][页负载...]
root  = magic "FFSIDE"(6) version(1) flags(1) platform(1) caseRule(1) storeFormat policyVersion generation
        chain[n × (32 字符代 id + 32B 清单 SHA-256)] owners[32 字符代 id] entryCount pageCount payloadOffset(u64)
        pages[n × (offset(u64) length(u32) 页 SHA-256 parent name)]      // (parent, name) 按平台比较器升序
page  = entryCount + 条目（name kind length lastWriteUtcTicks sha256 linkTarget internalAbsolute mode
        snapshotOnly owner 序号 ownerPath attributes policy）
```

- 一页对应一个父目录的直接子项，按名称排序；点查 = 二分页表 + 读 1 页；目录分页 = 读该父目录 1 页（或顺序页）。
- 绑定项：magic/版本、平台、大小写规则（Windows = OrdinalIgnoreCase，与 `ReFS.PathComparer` 一致）、库 `format` 标记（`FuFuReFS.Store/2/Windows`）、`PolicyVersion`、代 id、**整条存储父链的清单摘要**（与 Store 自己 `ManifestStamp` 证明同一口径），以及目标代的 `data.reclaimed` 标记。
- 写入：同目录临时文件 → `Flush(true)` → `File.Move(overwrite: true)` 原子改名；读取方任何一项校验失败都返回状态码给调用方，由调用方丢弃并可重建。

## 本轮结果（2026-12-15，`06ca976` 快照，1,103 条目）

环境：Windows 10.0.26300.0，SDK 11.0.101，运行时 8.0.34，Release，20 逻辑处理器，R 盘 ReFS（簇大小本轮未复测），未清系统缓存，未运行 LayerFS 或正式配对计时。逐次数据在 [cold.csv](results/2026-12-15/cold.csv)。

**冷读（新进程首读，3 样本中位数，ms）**

| 操作 | v2 | sidecar | 侧路读取字节 | 页 |
|---|---:|---:|---:|---:|
| `head`（固定成本参考） | 10.33 | — | — | — |
| 点查 `d000\f0`（owner=gen0） | 108.44 | 32.65 | 6,298 | 1 |
| 点查 `d050\new.txt`（owner=gen2） | 103.21 | 33.35 | 6,339 | 1 |
| 点查 `d000\nested\deep.txt`，含逐级祖先确认 | 105.68 | 36.86 | 8,061 | 3 |
| 目录分页 `d050`（11 子项） | 110.36 | 33.02 | 6,339 | 1 |
| 全量 `full` | 110.91（另 `RootHash` 14.9–21.2） | 36.02 | 62,670 | 102 |

**热进程冷索引（JIT/元数据/系统缓存已热，仍是一次完整装载，ms）**

| 操作 | v2 | sidecar |
|---|---:|---:|
| 点查 | 24.27 | 1.73 |
| 点查 + 祖先确认 | 25.57 | 1.74 |
| 目录分页 | 23.01 | 1.65 |
| 全量 | 19.70（另 `RootHash` 16.2–19.1） | 4.51 |

**同进程重复读（中位数，ms）**

| 操作 | v2 重复（读缓存命中 + 链复核；`Manifest` 每次重载） | sidecar 重复（每次重开重校验） | sidecar 进程内复用 |
|---|---:|---:|---:|
| 点查 | 1.17 | 1.23 | 0.28 |
| 目录分页 | 20.07 | 1.14 | 0.20 |
| 全量 | 20.34 | 4.13 | 0.52 |

**构建成本（`gen2`，独立进程，ms）**

| 阶段 | ms |
|---|---:|
| 走存储父链（`GetRevision` 逐代解码 + 清单摘要） | 176.41 |
| v2 导出（`ExportJsonLines` = 冷装载索引 + JSON） | 76.61 |
| 编码（102 页 + 根记录） | 32.37 |
| 写临时文件 + 刷盘 + 改名 | 3.30 |
| **合计** | **288.70** |
| 边际成本（编码 + 写入，写侧已有内存索引时的量级） | 35.67 |
| 重开 + 全量扫描核对 | 85.67 |
| 清单链字节 / 尖端清单 / 索引字节（根 5,728 + 102 页） | 62,055 / 679 / 62,670（1.0099×） |

**摊销与断点**（`break_even_reads = ceil(构建 / 每次节省)`，见 [amortization.csv](results/2026-12-15/amortization.csv)）

| 序列 | 操作 | v2 | sidecar | 节省 | 断点（完整构建） | 断点（边际构建） |
|---|---|---:|---:|---:|---:|---:|
| cold | 点查 | 108.44 | 32.65 | 75.79 | 4 | 1 |
| cold | 点查（gen2 owner） | 103.21 | 33.35 | 69.86 | 5 | 1 |
| cold | 点查 + 祖先确认 | 105.68 | 36.86 | 68.82 | 5 | 1 |
| cold | 目录分页 | 110.36 | 33.02 | 77.34 | 4 | 1 |
| cold | 全量 | 110.91 | 36.02 | 74.89 | 4 | 1 |
| warm | 点查 | 24.27 | 1.73 | 22.54 | 13 | 2 |
| warm | 点查 + 祖先确认 | 25.57 | 1.74 | 23.84 | 13 | 2 |
| warm | 目录分页 | 23.01 | 1.65 | 21.35 | 14 | 2 |
| warm | 全量 | 19.70 | 4.51 | 15.19 | 20 | 3 |

`diag.csv`：`lookup` 的 `LoadIndex` 阶段 102.87 ms，`full` 的 `LoadIndex` 107.43 ms（`--once` 单次冷调用，仍含进程首次预热，与 `wall_ms` 对照见同表）。

## 校验链与回退（[verify.csv](results/2026-12-15/verify.csv)，19 项全部按预期）

每个检查项使用独立的小库（4 文件 2 目录，`Initialize` → 改 1 个文件 → `Checkpoint` → 发布，链深 2）和独立索引，`status` 为侧路的拒绝/可用状态，`v2_result` 为回退到 v2 后的结果。

| 检查 | 侧路状态 | v2 回退 | 说明 |
|---|---|---|---|
| `baseline` | `ok` | ok | 内容、扫描条目（6 条）逐字段一致；`A\F0` 在 Windows 上命中（大小写规则一致） |
| `missing` | `missing` | ok | 没有索引文件即回退 |
| `truncate_root` / `truncate_pages` | `truncated` | ok，重建后 `ok` | 截断到 20 B / 截去 6 B 都在打开时拒绝 |
| `root_flip` | `root_digest` | ok，重建后 `ok` | 根体翻 1 bit |
| `page_flip` | `page_digest` | ok，重建后 `ok` | 只影响被改的页（未触及页仍可读，扫描与点查失败即丢弃整份） |
| `policy_forge` | `policy_version` | ok，重建后 `ok` | 用策略 9 构建、读者策略 1 拒绝；策略 9 的读者可读 |
| `case_forge` / `platform_forge` / `storeformat_forge` | `case_rule` / `platform` / `store_format` | ok，重建后 `ok` | 自洽重签但仍被绑定项拒绝 |
| `generation_forge` | `generation` | ok，重建后 `ok` | 文件名与根记录代 id 不一致 |
| `ancestor_flip` / `tip_flip` | `chain_mismatch` | `InvalidDataException` | 清单被改，v2 自己也拒绝同一文件 |
| `ancestor_missing` | `chain_missing` | `FileNotFoundException` | 父清单被删而数据目录仍在 |
| `gc_expire`（`KeepLast=1`） | `reclaimed` | `InvalidOperationException` | gen0 数据已回收；gen0 的 `files` 4→3 个文件，索引没有保活；gen1 索引仍 `ok` 且内容正确 |
| `gc_currentonly`（`CurrentOnly=true`） | `chain_mismatch`（gen0 为 `chain_missing`） | ok，重建后 `ok` | 尖端清单被截断重写、祖先代被删 |
| `missing_parent` | `missing_parent`（扫描） | ok | 普通点查仍返回条目；`Scan` 拒绝，祖先确认点查返回未找到 |
| `new_generation` | 新代 `missing`，旧代仍 `ok` | ok，重建新代后 `ok` | 每代一份；已发布代的索引不因 head 前移失效 |
| `selfconsistent_forge` | `ok`（**被接受**） | ok | 用真实链摘要重签、改动条目长度的伪造索引被接受：`forged_length=13`，v2 为 6 |

`selfconsistent_forge` 是信任边界：索引和 v2 清单一样只提供校验和（完整性），不提供认证。库目录是私有状态，能改写索引的写者同样能改写清单校验和；若需要更强保证，索引必须带密钥 MAC，或完全留在库自己的写入路径内。

## 限制与未验证项

- 小样本单机、单线程、不清系统缓存、3 个样本；数值用于定位成本，不能作为正式成绩，也不报 P95。
- 夹具只有普通文件与目录，未包含内部绝对链接、符号链接、联接点、Unix 模式、稀疏/只读/隐藏属性的往返（格式留了字段，没有样本）。
- 未覆盖：构建/读取期间的并发发布与截断、清单改名与索引改名之间崩溃、合并代与 `CompactEvery`/`RotateAfter` 轮换代、多进程同时构建同一代、回收后台与索引清理的竞争、超大单目录（一份目录一页，10 万文件的目录将是一张很大的页）。
- 索引不保存 `FileId`，因此不服务依赖活体身份的比对/分叉路径；不廉价提供 `RootHash`（需要该值的调用方仍要装载 v2，本样本 15–21 ms）。`Find` 点查不核对祖先目录，只有 `Scan` 与 `sidecar_walk` 核对。
- 独立进程构建需要先做一次完整 v2 导出（本样本 288.70 ms 中的 176.41 + 76.61 ms），生产中应改为发布路径里直接写盘（边际 = 编码 + 写入）。跨代空间、内存峰值、10k–300k 规模的缩放未在本轮测量（[DirectoryPages](../DirectoryPages/README.md) 的 10,101 条目样本显示 v2 重开约 505 ms、按页单条查询约 0.83 ms，只能作量级参考，不能替代本轮复测）。

## 判断

**值得在 `SnapshotStore` 内做一个受控原型，暂不建议直接默认启用。**

- 收益落在"同一代被多个新进程冷读"上：本样本新进程首读从约 105–110 ms 降到约 33–36 ms（其中约 10 ms 是 `Head` 固定成本、约 20 ms 是侧路自身首次调用预热），已预热进程的一次冷索引读取从 20–26 ms 降到 1.7–1.8 ms；收益随树规模放大，而侧路只读根记录与 1–3 页。失败回退成本有界：一次链摘要复核（相当于本样本已热的 1.2–1.7 ms）加正常的 v2 冷读。空间与清单链持平（1.0099×）。
- 代价集中在写侧与生命周期：每代都要重建（新代无索引即 `missing` 回退）；独立进程构建要 4–5 次冷读才回本，只有把构建放进发布路径（用内存里的索引直接编码写入）才做到 1 次冷读即回本；还需为库内新增一个区域并提供 GC 清扫、与截断/回收/合并/并发的交互回归。本轮的 19 项校验表明绑定与回退可以实现，但没有验证生产写入路径的并发与崩溃窗口。
- 同进程重复读没有收益：v2 自己的读缓存命中 1.17 ms，侧路逐次重校验 1.23 ms 并不更快，只有进程内信任复用（0.28 ms）才更快，而这正是 v2 读缓存已经提供的量级。因此 E 项第二点的"热点小文件只读缓存"不因本轮发现而改变，仍以既有 Pack 结论为准。
- 推进条件建议：真实负载里存在"同一代被多个短命进程读"或"历史代遍历"；在 `SnapshotStore` 内部原型完成后，用 10k 级夹具和真实发布频率，补齐并发发布/截断/GC 与祖先校验（`FindVerified` 或打开后全量扫描）的回归，再决定是否默认启用；`ReadIndexCacheEntries`、旧路径与关闭开关必须保留。
