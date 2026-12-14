---
name: fufurefs-workspace
description: 使用 FuFuReFS.Store 创建、保存、发布和回收受管工作区。
---

# 工作区操作

1. 确认存储目录与源、工作区互不包含。打开旧库前停用旧写者并留存副本，Store v2 会自动升级 v1。首次用 `Initialize` 导入静止的源。`Fork` 创建完整的新目录。`Attach` 绑定已有目录，保留其文件。使用 `ForkDeferred` 时，先用 `EnsureMaterializedAsync` 等待要读的路径，交给外部进程前必须等待 `GetExecutionRootAsync`。
2. 在一次任务完成、执行可能破坏文件的操作前和交还工作区前暂停写入，关闭文件写句柄，调用 `Checkpoint`。它只推进本地检查点。记录返回的 ID，跨回收保留时调用 `Pin`。`SnapshotOnly` 文件随源码恢复，不显示在普通差异里。
3. 保存分叉时的 `Base`。发布要显式携带期望的旧代。`Published` 为假时保留本地修改，使用 `PlanMerge` 查冲突，禁止盲目更新期望值重试。`ConflictWatch.Poll` 报告重叠编辑时先协调写者。在检查点边界用 `RefreshFrom` 更新未触碰的文件，未解决的路径交给负责人。需要还原时先暂停所有写者并记录 `Restore` 返回的保护检查点。
4. `Dispose` 只释放租约。确认工作区可以删除后才调用 `Destroy`。只有 `Fork` 所有的目录会被删除。共享只读目录的链接指向其他工作区也在用的源，不能在其中安装、清理或修改文件。需要写入时选择独立克隆。

未完成的分叉无法作为检查点重新打开。先停止写入并释放租约，用 `DetachIncompleteFork` 保留文件并解除登记。`DiscardIncompleteFork` 会删除整棵目录，包括本地编辑。GC 默认保留每个根最近 32 层的内容，`GetRevision(id).DataReclaimed` 表示该代已无法还原。`CurrentOnly` 会截断历史。

使用宿主给出的后端能力标志。Git 操作保留在宿主，库不执行 Git。没有明确授权时不发布外部内容、不更改默认后端、不清除历史。
