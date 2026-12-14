# 分代工作区开发版

2026 年 12 月 14 日 · Store v2 存储格式 · .NET 8

**已有存储升级前，先停止使用同一存储的旧进程并保存完整副本。** `SnapshotStore.Open` 首次打开同平台 v1 存储会就地升级。原来的 `MergeRules.ContentMerger` 实现也需要迁移到流式接口。核心 `FuFuReFS` 及文件级 `ContentStore` 的格式不受影响。

## 从静止的源建立分支

引用 `src/FuFuReFS.Store/FuFuReFS.Store.csproj`。新程序集依赖 `FuFuReFS`，两个项目都只依赖 .NET 8 和系统接口。现有文件级 `ContentStore` 独立保留。新存储的工作区和基线位于普通目录，不依赖挂载服务。

```csharp
using FuFuReFS;
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history", new StoreOptions
{
    PolicyVersion = "project-v1",
    Policy = p => Path.GetFileName(p) switch
    {
        ".git" => EntryPolicy.Exclude,
        "bin" or "obj" or "target" => EntryPolicy.SnapshotOnly,
        _ => EntryPolicy.Track
    }
});
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");
using var work = store.Fork("main", @"R:\work-01");
var expected = work.Base;
File.WriteAllText(Path.Combine(work.Root, "note.txt"), "hello");
var saved = work.Checkpoint();
store.Pin(saved.Id);
var result = store.Publish(work, "main", expected);
if (!result.Published)
{
    var plan = store.PlanMerge(saved.Id, result.Head, new MergeRules());
    Console.WriteLine($"Conflicts {plan.ConflictCount}");
}
```

源、受管工作区、私有存储必须互不包含。保存、还原与热刷新前暂停所有写者并关闭写入句柄。不要将存储目录开放给不可信写者。`Attach` 不覆盖已有目录，`OpenWorkspace` 恢复已登记的绑定，`Dispose` 释放租约。`Destroy` 只删除库创建的工作区，附加目录仅解除登记。`ForgetWorkspace` 用于显式放弃已关闭的绑定。

## 版本、迁移与历史

`format` 标记为 `FuFuReFS.Store/2/Windows` 或 `FuFuReFS.Store/2/Unix`。`generations/<ID>/manifest.bin` 包含 `FFGEN` 和版本字节、32 字节 SHA-256 校验值、Brotli 压缩的 JSON。`ExportJsonLines` 导出展开后的条目。`GetRevision(id)` 可查询以下信息。

| 字段 | 含义 |
|---|---|
| `StorageParent`、`Depth` | 从完整清单展开到当前代所需的增量链。`CompactEvery` 默认 32，写完整索引时深度归零 |
| `LogicalParents` | 普通检查点和压缩点保留前一代。合并代记录本地与远端两个父代。首次导入无父代 |
| `CreatedUtc` | 计算保留时间窗所用的 UTC 时间。迁移时采用旧清单的最后写入时间 |
| `HistoryTruncated` | 更早的祖先不可考，或者调用方已选择截断历史 |
| `DataReclaimed` | 该代只保留清单。仍可做差异比较，无法读取内容、分叉、恢复或重新固定 |

文件条目以 `Owner` 和可选的 `OwnerPath` 指向不可变数据。目录改名可以保留原有物理路径。同一份数据在多个目标路径物化时，轮换按目标数分别预留克隆次数。某个内容所属代的清单即使已经删除，后代仍在使用的字节也会保留。

升级在打开锁和独占存储锁保护下进行。程序先校验旧清单，再写 `/migrating` 标记并逐个原子替换清单，最后发布 v2 格式。中途退出后用新版再次打开即可继续。旧版拒绝打开迁移中和已升级的库。v1 的已知增量父代会保留，无法区分起点、压缩点和合并点的无父清单会标为截断。要回到 v1 需恢复升级前的副本。

## 检查点与恢复

首次导入、换根、文件身份有歧义或 USN 日志失效时需要扫描。ReFS 上有连续日志时，普通改写只核对脏文件。新建、删除、移动或改名目录时，从身份稳定的父目录枚举变化子树，按文件身份复用未改内容的哈希与所属代。同一轮有写入记录的文件仍会重新哈希。复杂的硬链接、重解析点或根身份变更可能回退到完整扫描。

- `Checkpoint.Incremental` 与 `FallbackReason` 说明本次路径。`JournalRecords` 含卷中其他活动，`HashedFiles`、`ReusedHashes`、`ScannedDirectories` 统计发现变更时的工作量，不包含另行验证新副本所做的哈希。
- 没有可靠日志时默认重新校验内容。显式开启 `TrustMetadataOnRescan` 后，在根身份一致且文件身份唯一时，可以按文件 ID、长度和修改时间复用哈希。这会漏掉元数据完全相同的原地改写。改变路径策略时请递增 `PolicyVersion`。
- `InspectChanges` 不推进游标。跨进程重开要重建内存索引。每次分叉的根身份都不同，第一次检查点可能需要扫描整树。
- `Restore` 会先保存并固定保护检查点。恢复逐路径执行，遇到未跟踪内容阻挡目录删除会失败。取消或中断可能留下部分修改，先核对保护检查点再恢复。`RefreshFrom` 同样固定操作前的版本。无冲突时记录两个父代并更新 `Base`，有冲突时保留本地文件和原基线。`ConflictWatch` 用于预警，写入仍需协调。

## 三方合并与并发发布

`FindMergeBase(ours, theirs)` 在逻辑历史上求唯一的最佳共同祖先。`PlanMerge(ours, theirs, rules)` 自动选择基线，也可使用 `PlanMerge(baseline, ours, theirs, rules)` 检查指定基线。无共同祖先、存在多个最佳祖先，或截断导致无法确定基线时，自动选择会抛出 `InvalidOperationException`。已经证明一侧是另一侧祖先时可以直接使用该代。若基线清单存在但内容已回收，需要读取该内容的合并路径会报告冲突。

`Publish` 只发布最近完成的检查点。期望值过期时，返回 `Published=false` 和观察到的分支头。检查新头和本地差异后再决定是否传入 `MergeRules` 请求合并。仅换一个新的期望值重试普通发布可能覆盖他人的工作。合并发布不会改写本地文件，使用 `RefreshFrom` 或 `Restore` 显式同步。`Regenerate` 路径交给调用方重建。`Published=true` 且 `WorkspaceUpdateError` 非空表示指针已切换，需核对工作区登记，避免重复发布。

理解并发发布时需要考虑三点。

1. 规划、执行回调和写候选代都在分支锁外。最后持锁复核分支头，竞争失利者可能已经算完一整轮合并。回调应能安全重试，避免产生外部副作用。
2. 输掉最终比较的完整候选代没有分支引用，留给下次 GC。构造失败或被拒绝时，库会尝试清理尚未发布的暂存目录。
3. 规划到发布期间持有共享存储锁。大合并会推迟需要独占锁的 GC 和备份规划，超过锁等待期限可能引发 I/O 异常。

### 迁移内容合并回调

`MergeInput` 提供 `RelativePath`、只读的 `Base`、`Ours`、`Theirs`、只可向前写的 `Output` 和 `CancellationToken`。双方各自新增同一路径时 `Base` 为 `null`。流只在回调内有效，不要释放它们。以下示例只演示输出协议，明确采用本地文本。

```csharp
var rules = new MergeRules().Add("notes/**", MergeStrategy.ContentMerge);
rules.ContentMerger = input =>
{
    input.CancellationToken.ThrowIfCancellationRequested();
    input.Ours.CopyTo(input.Output);
    return MergeOutput.Written;
};
```

`Written` 接受已经写入的内容，写入零字节表示空文件。`Delete` 表示删除，`Conflict` 终止本次合并发布。库边写临时文件边计算 SHA-256。`MaxContentBytes` 默认 8 MiB，逐份限制输入及输出。负值无效，零仅允许空内容。包含 NUL、无法严格解码为 UTF-8、输入超限或缺少可用基线内容时，规划直接报告冲突。检查文本会额外读取输入一次。输出超过限制或可用逻辑字节预算时，候选代不会发布。`ContentMergeCount` 统计计划中的路径，不能据此推断回调次数。

## 预热池和后台分叉

`WarmPool` 在私有目录预制普通工作区。`WarmAsync` 优先把旧条目更新到当前分支头。同一存储链上的多次发布按路径合并增量，跨压缩点或分叉时比较完整索引。`AdvanceRatio` 默认 0.2，分子是变更路径数，分母是新头的条目数，目录也计入，最小分母为 1。超限、应用失败或更新中被取消的条目会丢弃。`EvictStale()` 直接删除所有空闲的旧条目。

`RentAsync` 只剩旧条目且有空闲构建槽时，会同步尝试前移一个条目。没有可用条目就直接分叉。`Snapshot()` 报告 `Advanced`、`AdvanceFailed`、`Adopted` 和 `ColdRents`。变更多个大文件时，验证成本可能高于直接克隆，可传 `preferWarm: false`。预热目录不固定历史代，必须阻止其他进程修改。`Dispose` 会取消后台维护并等待在途操作结束，已租出的工作区由调用方管理。

`Fork` 保持同步完整分叉。`ForkDeferred` 先准备目录、链接和 `InitialPaths`，其余文件默认每批 256 个，后台持续补齐。统一后端可设置 `ForkRequest.Deferred`。首批或优先路径涉及链接时，保守地等待完整树。以下代码沿用前面的 `store`。

```csharp
using var view = store.ForkDeferred("main", @"R:\work-02", new()
{
    InitialPaths = ["README.md"],
    BatchSize = 128
});
await view.EnsureMaterializedAsync("src");
var files = Directory.GetFiles(Path.Combine(view.Root, "src"));
var executionRoot = await view.GetExecutionRootAsync();
```

示例假定基线含 `src` 目录。`EnsureMaterializedAsync` 只保证快照中该路径或子树补齐，不保证路径存在。只访问已就绪的路径，不移动或删除后台仍在填充的父目录。任意外部命令或全树遍历须先等待 `GetExecutionRootAsync()` 或 `WaitForReadyAsync()`。检查点、预览、还原、刷新、差异和发布会自行等待。取消单个等待不会取消整个分叉。创建时传入的取消令牌则覆盖后台复制。

`PendingFiles` 只表示排队和在途文件数。以等待成功或 `IsMaterialized` 确认完整性。`Dispose` 会等待复制结束并释放租约，`Destroy` 会取消并等待写入结束后删除自有目录。发生冲突、取消或进程中断时，未完成标记会阻止重开和检查点。释放租约后，优先用 `DetachIncompleteFork` 解除绑定并保留现场，再到新目录重建。只有确认可以丢弃全部本地编辑时才用 `DiscardIncompleteFork`。

## 回收、备份与共享依赖

`CollectGarbage` 的根包括分支头、`Pin` 固定的代、受保护工作区的 `Current` 和 `Base`。默认保留已关闭的绑定。`KeepClosedWorkspaces=false` 可放弃已关闭的完整绑定。未完成分叉保留到显式处理。还原和刷新产生的保护检查点在确认无须撤销后可 `Unpin`。

- `KeepLast` 默认 32，最小为 1。按到任一根的最短逻辑距离计层，包含根并沿合并的两个父代遍历。`RetentionWindow` 额外保留时间窗内的内容。超出策略的代仍保留可达清单，写入 `data.reclaimed` 后才清除无引用文件。延长窗口不会恢复已回收的内容。
- `CurrentOnly=true` 会把每个根改写成完整清单，移除父代并标记截断。这个显式操作会失去早期历史。先用 `DryRun=true` 检查 `ExpiredSnapshots` 和 `TruncatedSnapshots`，再决定是否执行。
- `BudgetBytes` 按 `generations` 下的逻辑字节计算。零表示清除全部符合条件的对象。正值表示达到预算就停止清除，已低于预算时跳过回收。受保护对象过大时 `OverBudget=true`。`MinimumAge` 延迟清除新对象。`RemainingBytes` 在实际执行时包含新标记与重写的清单，预览不会写入这些文件，估算可能有偏差。
- `PlanBackup` 保留可达清单和回收状态，相同摘要的数据只列一份，列出恢复所需的所有物理路径。复制计划所列内容期间仍要暂停修改和回收。轮换副本可以重建。
- `SharedDependencies.ReadOnly` 在 Windows 上用 junction 指向可信目录。只读属性只能防误写。需要独立修改时使用可写副本。
