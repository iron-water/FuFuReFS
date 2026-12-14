# FuFuReFS 后续提案验收

2026 年 12 月 14 日 · 对照 `e31ecff` · 本地开发源码

**版本历史现在可以跨压缩点和双父合并保留。** 在本机小样本里，新建目录和目录改名不再触发整树哈希。每 6 秒发布一次时，10 次租用的冷分叉从 9 次降到 0 次。FuFuCode 固定源码副本首次读文件用时从 724 ms 降到 270 ms，随后外部进程看到了全部 1,559 个文件。

这是定向验收。没有恢复 30 万文件压测、长期耐久或引用配额实验。未对 10 万文件以上的真实仓库、生产 Graph 分布或其他机器作性能承诺。本次验收单独测量 FuFuReFS。随后使用 LayerFS 上游用例的测量见[上游基准对照](FuFuReFS-LayerFS-上游基准对照.md)，早期负载对比见[规模对照](FuFuReFS-scale-vs-LayerFS.md)。

## 1. 实施与验收状态

| 提案 | 已完成 | 仍有限制 |
|---|---|---|
| 0　存储链和版本历史 | [历史与迁移](../src/FuFuReFS.Store/History.cs)分离 `StorageParent` 和 `LogicalParents`。[回收](../src/FuFuReFS.Store/Retention.cs)沿双父历史保留清单，按可恢复快照的文件引用保留数据。跨压缩合并、旧库迁移、截断及备份回归通过 | v1 从未保存的父边无法重建，标记 `HistoryTruncated`。首次打开会升级格式，升级前要停旧进程并留存副本 |
| A　检查点 | [捕获](../src/FuFuReFS.Store/Capture.cs)用 USN 身份重扫受影响目录。目录改名样本复用全部 100 个子文件哈希。新建目录和普通改写都在十毫秒上下 | 冷启动、身份歧义或日志失效会扫描，改名仍需更新后代路径。未在 30 万文件规模验收 |
| B　预热池 | [旧条目前移](../src/FuFuReFS.Store/WarmPool.cs)支持多代删除再创建，超过比例或失败时淘汰。每分钟发布 10 次的定向样本满足冷分叉低于 10% 的目标 | 只测一个池、单租用者、小文件和单路径变更。多代跨压缩点可能需要完整索引比较 |
| C　合并 | [内容合并](../src/FuFuReFS.Store/StreamingMerge.cs)改用流式回调，逐份检查大小和文本类型，边写边哈希。三个 100 MiB 输入通过，超限实验均拒绝回调。已记录分支锁及 GC 的边界 | 读取输入验证文本会增加 I/O。调用方自己缓存全部输入仍会占用内存 |
| 第一阶段按需物化 | [后台分叉](../src/FuFuReFS.Store/DeferredFork.cs)提供首批路径、优先读取、完整树等待和未完成分叉恢复。FuFuCode 首读小于 1 秒 | 仅选择加入的 refs 分叉接入。仍会生成整棵树，不减少最终的克隆总量 |

**兼容性与默认值**　仅分代存储升级为 v2。旧版拒绝新格式，回退需恢复原副本。`MergeRules.ContentMerger` 为本次公开接口变更。默认保留每个受保护根最近 32 层的可还原内容，历史清单继续可达。`CurrentOnly` 截断需显式选择。丢失可靠日志时默认重新哈希，`TrustMetadataOnRescan` 需显式开启。预热池变化比例默认 20%，内容回调默认每份输入及输出上限 8 MiB。`Fork` 仍交付完整目录。操作与迁移示例见[使用指南](FuFuReFS-分代工作区.md)。

## 2. 样本和方法

Windows 10.0.26300.0，.NET 8.0.34，20 个逻辑处理器。测试目录在 R 盘 ReFS Dev Drive，簇大小 4,096 字节，支持块克隆。实验只使用专属目录，未修改卷和 USN 配置。除权限对照外，Windows 定向测量使用提权进程。计时含进程内预热状态、磁盘缓存和后台负载差异。单次读数不提供统计显著性。

[原始逐轮数据摘录](../benchmarks/FollowUp/results/2026-12-14/)已去掉主机路径、卷标识和随机代 ID。`legacy` 代表冻结的 `e31ecff`，`current` 代表本轮开发版。检查点、合并和流式内存取对应功能实现后的样本，配对预热使用多代前移和取消修正后的构建。FuFuCode 计时采于创建请求与后台任务生命周期分离之前，分离后另作功能回归。两组探针使用相同种子和选项。

### 目录检查点

`--files 1000` 生成 1,000 个基础文件和 100 个专门用于改名的文件。先做一次不计时的初始检查点，再依次新建空目录、改写一个文件、改名含 100 个文件的目录。只计 `Checkpoint()`，校验在计时外。旧版只有改写单文件走增量，新版三项均走增量。[逐项 CSV](../benchmarks/FollowUp/results/2026-12-14/checkpoints.csv)

| 操作 | 旧版 ms | 开发版 ms | 新版变化路径 | 重算哈希 | 复用哈希 | 扫描目录 |
|---|---:|---:|---:|---:|---:|---:|
| 新建空目录 | 93.218 | 11.672 | 1 | 0 | 0 | 2 |
| 改写一个文件 | 6.736 | 7.895 | 1 | 1 | 0 | 0 |
| 目录改名 | 163.318 | 6.902 | 202 | 0 | 100 | 2 |

新建目录耗时为原来的约 1/8，改名约为原来的 1/24。单文件改写这次增加了 1.159 ms，无法据此判断稳定退化或提速。改名的 202 条路径包含 101 条旧路径和 101 条新路径。重用哈希省去了文件内容读取，仍需枚举移动的子树。改名样本比对了树摘要、100 个文件的磁盘内容和清单，另抽查 3 个存储文件。未开启全树逐文件复核。

另有一项 ReFS 回归覆盖移动文件后又在原位置写入相同内容。两条路径复用同一份存储数据时，轮换计数按两个目标分别预留。测试把后台批次设为 1，核对两份文件的完整内容和计数 2。此次修正晚于上述计时样本，未重新触发引用上限。

### 预热租用

`--files 200` 外加种子内固定的 100 个文件，池容量 2，并发构建上限 1。第 0 轮显式预热 2 份。每 6 秒发布一个单文件变更，每轮在同一新头上先直接分叉，再租用池条目。两次实验各 10 轮，各通过 25 项核对。最后一次发布分别始于 54,002.63 和 54,005.94 ms。[逐轮 CSV](../benchmarks/FollowUp/results/2026-12-14/warm.csv)

| 版本 | 冷分叉 | 全部池租用均值 ms | 直接分叉均值 ms | 首次显式预热 ms | 淘汰 |
|---|---:|---:|---:|---:|---:|
| `e31ecff` | 9/10 | 109.413 | 83.215 | 173.936 | 18 |
| 开发版 | 0/10 | 11.515 | 75.470 | 135.471 | 0 |

均值取全部 10 次 `poolMs`，含失败后冷分叉的时间。首次显式预热、后台补充、工作区销毁独立于租用计时。新版汇总 `Advanced=18`、`AdvanceFailed=0`，一次发布可前移多个条目。同步更新空闲副本占用租用路径时间。先直接分叉的顺序会给后台工作额外时间，本轮不能推断突发多租用者的尾延迟。

### 流式合并

独立进程运行，每次有基线、己方、对方三份等大 UTF-8 输入。先将上限设为单份长度减 1 字节，确认出现冲突且回调次数为零。再将上限放宽到单份实际大小，回调读完三份流，把己方写到受限输出流，验证回调恰好一次且 SHA-256 一致。100 MiB 需要显式放宽默认上限。[逐项 CSV](../benchmarks/FollowUp/results/2026-12-14/stream.csv)

| 单份输入 | 发布用时 ms | 发布前工作集字节 | 进程峰值工作集 | 发布期间托管分配字节 |
|---|---:|---:|---:|---:|
| 1 MiB | 22.627 | 39,682,048 | 37.91 MiB | 398,712 |
| 100 MiB | 749.160 | 42,770,432 | 42.26 MiB | 398,712 |

输入总量从 3 MiB 增至 300 MiB 时，两个进程峰值相差约 4.35 MiB。峰值覆盖进程启动、构造样本与发布，不等同于回调的独占内存。固定三方规划样本在两版都得到 10 个条目、2 个 `ContentMerge`、2 个冲突，最终均拒绝发布。`ContentMergeCount` 统计选中的路径，规划有冲突时不会执行发布回调。该样本不能用于判断真实用户的冲突频率。

## 3. 现实仓库与消费端

### E2 克隆与分叉交付

选择本机使用的 FuFuCode 固定提交 `4dcc1dc5`，只使用隔离副本。整树与 Git 工作树生成的内容不同，下面只比较各自完成操作所需的时间。工作树不包含完整 `.git` 目录。[克隆 CSV](../benchmarks/FollowUp/results/2026-12-14/clone.csv)

| 路径 | 文件 | 逻辑字节 | 墙钟 ms |
|---|---:|---:|---:|
| FuFuReFS 克隆 | 1,584 | 24,496,938 | 245.674 |
| Git worktree | 1,560 | 19,040,837 | 897.830 |
| robocopy | 1,584 | 24,496,938 | 1,599.173 |

FuFuReFS 共享了 21,504,000 字节，物理复制 2,992,938 字节，引用上限回退 0 次。FuFuReFS 和 robocopy 抽样不匹配均为 0。首次尝试的 Windows 命令行引号导致 Git 和 robocopy 返回 128 和 16，已修正 `cmd.exe /d /s /c` 的传参，表格只列修正后的成功结果。

FuFuCode 的开发源码通过 `FuFuReFSCheckout` 指向本轮库。`RefsCheckpointHistory` 排除 `.git`，分叉清单含 1,559 个文件。排除基线导入、创建检查点和预先读取清单数目的耗时，从调用 `ForkAsync` 开始累计到各个节点。`read_file` 读取 `src/FuFuCode.Fumo/Workspace/WorkspaceService.cs` 首行。`run_command` 实际启动 PowerShell 并递归核对文件数。[宿主 CSV](../benchmarks/FollowUp/results/2026-12-14/host.csv)

| 模式 | 分叉返回 ms | 首读返回 ms | 外部命令结束 ms | 进程看到的文件 |
|---|---:|---:|---:|---:|
| 同步完整分叉 | 719.58 | 724.34 | 1,498.04 | 1,559 |
| 后台分叉 | 101.65 | 269.67 | 1,398.91 | 1,559 |

首次读取提前了约 455 ms。完整树命令的完成时间只提前约 99 ms，包含 PowerShell 启动和枚举。两种模式均在本样本满足一秒内首读。命令检查文件数，内容正确性另由 Store 的内容、移动、冲突和路径回归覆盖。

消费端保留默认 `shadow-git` 和已有会话的 ID 格式。开发构建存在 `DeferredFork.cs`、显式启用 `FUFUCODE_REFS_DEFERRED_FORK=1` 且没有共享依赖时，refs 分叉可先交回目录。先补齐 `.fumo`、`.gitignore` 和 `AGENTS.md`。指定路径的 `read_file`、`list_dir`、`glob_files` 和 `grep_search` 会优先补齐目标和相关忽略规则。无指定范围的访问、写工具、外部命令和检查点等完整树。其他进程在持久状态就绪前不能打开视图。进程崩溃或后台失败不会自动续传，先保留现场，再从原始检查点重建。

### Graph 复盘范围

离线模型在同一源码样本完成一个受控 Graph 工单，指定读取一个文件、写入一个新文件，生成 3 条工作区检查点记录和候选清单。该流程仍用 Git 候选发布，未经过 Store 的预热池和内容合并器。指定读取 1 个文件无法估计真实代理的读取比例。真实 Graph 冷分叉率、内容合并次数和读取分布仍未知。暂缓只读代理直读存储和内建行级合并。未访问实际会话或向外部模型发送内容。

## 4. 机制实验与后续决定

### E1 日志顺序和等待

同一台机器分别使用提权进程和同账户的非提权桌面进程。两者的 20 类操作都有匹配记录。新建目录得到 `FILE_CREATE` 后接 `FILE_CREATE|CLOSE`。目录改名、跨父移动和仅改大小写的文件改名均依次出现旧名、新名、新名加关闭。删除空目录得到删除加关闭。捕获依靠身份和重扫确认结果，不要求每次都出现完全相同的记录序列。

| 进程与接口 | 写入至返回 ms | 取消至返回 ms | 结果 |
|---|---:|---:|---|
| 提权，普通接口 | 0.606 | 0.876 | 匹配目标，取消返回 995 |
| 提权，命名卷接口 | 0.545 | 0.427 | 匹配目标，取消返回 995 |
| 非提权，普通接口 | 0.372 | 0.918 | 匹配目标，取消返回 995 |
| 非提权，命名卷接口 | — | — | 打开命名卷被拒绝，Win32 5 |

[提权记录](../benchmarks/FollowUp/results/2026-12-14/usn.csv)和[非提权记录](../benchmarks/FollowUp/results/2026-12-14/usn-standard.csv)包含每次操作的顺序。非提权实验确认进程 `elevated=False`，未更改用户组、卷或日志配置。另一次仅禁用管理员角色但 `elevated=True` 的受限令牌结果未混入本表。初版重叠 I/O 写入唤醒报 1784，最终使用同步句柄、独立线程和 `CancelSynchronousIo`。仅确认本机能阻塞等待与取消，尚未评估整卷写入噪声、多订阅者线程成本或长期稳定性。生产监视仍用轮询。

### E3 构建缓存与路径

首次复制过滤旧构建输出，之后保留刚生成的 `bin`、`obj` 或 `target`。各成功样本退出码均为 0，抽查的模板文件大小和修改时间一致。以实际编译日志判断命中。[构建 CSV](../benchmarks/FollowUp/results/2026-12-14/build-cache.csv)

| 样本 | 原路径冷构建 ms | 原路径热构建 ms | 带输出换路径 ms | 先构建再改名 ms |
|---|---:|---:|---:|---:|
| FuFuReFS 核心，.NET | 4,633.020 | 2,150.190 | 4,898.970 | 4,824.267 |
| `layerfs-telemetry`，Rust | 2,210.224 | 194.864 | 207.064 | 209.943 |

.NET 使用 `dotnet build src\FuFuReFS\FuFuReFS.csproj -c Release -p:NuGetAudit=false -v:normal`。原路径重建跳过 `CoreCompile`，换路径后调用了 `csc.exe`。Rust 使用 `cargo build --offline --locked --lib -v`，原路径热构建、换路径及目录改名均显示 `Fresh`。完整 LayerFS 工作区离线解析缺 `fuser`，因此表中仅有独立的 `layerfs-telemetry` 库，不能推广到所有 Rust 工程。

当前保留 `SnapshotOnly` 携带构建产物的能力。在 .NET 构建场景优先考虑由宿主复用稳定的工作路径。通用库不自动重写构建输出中的绝对路径。Linux FICLONE、VHDX 差异盘、ProjFS、WinFsp 和 Chrix 均未接入。

## 5. 验证与复现

解决方案和三个探针均按 Release、警告视为错误构建通过。以下数字是每次独立运行的通过项，多个环境覆盖的逻辑有重合。

| 入口 | 结果 |
|---|---|
| `FuFuReFS.Tests --refs` | 94 项通过，含可携检查 |
| `FuFuReFS.Store.Tests` | Windows 普通目录 273 项，ReFS 288 项，WSL 271 项，含 v1 只有数据没有所属代清单的备份恢复 |
| `StoreChecks` | smoke 32 项、三轮并发 publish 33 项、lease 15 项、两次中断 crash 18 项通过 |
| `FuFuCode.Store.Tests` | 开发版完整与后台分叉带源码样本各 28 项。请求取消后持久分叉与固定依赖兼容检查各 26 项 |
| `FuFuCode.Fumo.Tests` | 05、08、09、read、output、concurrency 共 209 项通过 |

并发检查器原先期待过期写者抛异常，实际接口正常返回 `Published=false`。已校正检查器，增加分轮标记隔离、全部返回获胜头及失败方文件未混入检查。两次发布子进程中断后，恢复的 8 个文件均只含同一版本，重开可继续发布和回收。未做反复强杀或断电耐久验证。

WSL 使用 Ubuntu 26.04 的 .NET 10 运行 `net8.0` 程序集并允许主版本前滚。另用 Linux SDK 10.0.404、Windows 上已有的 .NET 8 参考程序集及 `UseAppHost=false` 离线编译通过，运行 270 项通过。之后增加的一项旧备份回归包含在上表的 271 项跨平台运行中。未安装新运行时。

[FollowUp 用法](../benchmarks/FollowUp/README.md)、[Planning 用法](../benchmarks/Planning/README.md)和[StoreChecks 用法](../benchmarks/StoreChecks/README.md)列出选项及清理方式。`$parent` 应指向已存在的专属 ReFS 目录。旧版和当前版需分开构建，避免误用相同输出文件。以下命令对应当前版定向样本。

```powershell
dotnet run --project benchmarks/Planning -c Release -- e1-usn --parent $parent --read-target 0 --wait
dotnet run --project benchmarks/FollowUp -c Release -- checkpoints $parent --files 1000
dotnet run --project benchmarks/FollowUp -c Release --no-build -- warm $parent --files 200 --publishes 10 --interval-ms 6000 --warm-every 10 --warm-capacity 2
dotnet run --project benchmarks/FollowUp -c Release --no-build -- merge $parent
dotnet run --project benchmarks/FollowUp -c Release --no-build -- stream $parent --mib 1
dotnet run --project benchmarks/FollowUp -c Release --no-build -- stream $parent --mib 100
dotnet run --project benchmarks/StoreChecks -c Release -- publish $parent --rounds 3 --workers 4
```
