# 分代工作区开发版

2026 年 12 月 13 日。此文记录《发展规划》核对后的实现。之前的核对表、性能数字均描述旧库，不能直接作为本版检查点的性能数据。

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
    var plan = store.PlanMerge(expected, saved.Id, result.Head, new MergeRules());
    Console.WriteLine($"Conflicts: {plan.ConflictCount}");
}
```

源、受管工作区、私有存储必须互不包含。保存、还原与热刷新前暂停所有写者并关闭写入句柄。不要将存储目录开放给不可信写者。`Attach` 不覆盖已有目录，`OpenWorkspace` 恢复已登记的绑定，`Dispose` 释放租约。`Destroy` 只删除库创建的工作区，附加目录仅解除登记。`ForgetWorkspace` 用于显式放弃已关闭的绑定。

## 持久化、回退与维护

- `generations/<随机 ID>/manifest.bin` 使用版本头、SHA-256 校验和 Brotli 压缩的 JSON 数据。增量代包含更新、删除、内容所属代和游标，默认每 32 代写完整索引。普通文件按相对路径保存，未变内容沿用旧代。`ExportJsonLines` 用于检查展开结果。
- `Checkpoint` 默认记录全部普通文件的内容哈希。首次建索引、身份歧义、目录拓扑变动、日志失效及非 ReFS 卷走扫描。日常已知改写只读取脏文件，增删改名会核对受影响目录。策略变化时同步更换 `PolicyVersion`。跨进程重新打开需要重建内存索引。
- `Restore` 自动保存并固定保护检查点。恢复逐路径执行，遇到未跟踪内容阻挡目录删除会失败。取消或中断可能留下部分修改，先核对保护检查点再恢复。`RefreshFrom` 保留本地冲突并报告路径。`ConflictWatch` 用于预警，不能代替写入协调。
- `Publish` 仅推进已保存的代。过期期望值一律失败。调用方读到新头后可用 `MergeRules` 再请求三方合并，`Regenerate` 的路径由调用方重建。合并发布不改本地文件。固定检查点和活动工作区是回收根。`CollectGarbage` 默认还保留已关闭的绑定。显式设置 `KeepClosedWorkspaces=false` 将放弃其恢复记录。`BudgetBytes` 使用逻辑字节，活跃根超过预算时返回 `OverBudget`。需要保留历史时使用 `Pin`，确认可回收再 `Unpin`。备份复制期间应暂停修改与回收。
- `WarmPool` 在存储的同级目录预制工作区。`SharedDependencies.ReadOnly` 使用 Windows junction，指向声明的可信目录。只读属性防误写，不能阻止新增、删除或强制修改。对需要隔离的依赖使用可写副本。
