# FuFuReFS

**面向 `.NET 11` 的高速写时复制目录克隆与分代工作区引擎 —— 无需虚拟盘驱动、无需后台服务、零第三方依赖。**

当你需要让多个 AI 编程助手、并行测试任务或构建流水线同时改动同一份大型代码库，又不想每次复制几万个文件等上几十秒、或者把 SSD 空间成倍撑爆时，**FuFuReFS** 可以帮你在 Windows ReFS、macOS APFS 和 Linux（`btrfs` / XFS）上近乎零拷贝地分出相互独立的真实工作目录；再配合可选的 **`FuFuReFS.Store`**，直接获得本地分支、快照检查点、历史追溯、三方合并，甚至**不落盘目录就能直接读写与改代码**的能力，而且全程不依赖 `git` 命令行。

[English](README.md) · **简体中文** · [中文 Wiki](https://github.com/iron-water/FuFuReFS/wiki) · [English Wiki](https://github.com/iron-water/FuFuReFS/wiki/English) · [开源许可](LICENSE)

---

## 为什么选择 FuFuReFS？

- **需要真实目录时，它就是普通文件夹**：不同于 FUSE 或系统占位符驱动，分出来的工作区是磁盘上货真价实的可写目录，各类编译器、脚本、Shell 和测试工具都能直接运行，不用装任何驱动。
- **支持写时复制的系统自动省空间，不支持的系统平滑接管**：在 ReFS、APFS、btrfs、XFS reflink 上未改动文件共享物理簇，只有写入时才分配新块；切到 NTFS、ext4 或跨盘操作时自动回退为高速多线程物理复制，业务代码无需改动。
- **纯代码编辑阶段甚至不用建目录**：通过 `LogicalWorkspace`，在存储里就能直接读文件、全文检索、局部改写、重命名移动、三方合并；真正要跑外部编译或测试命令时，再按需一键生成物理工作区。
- **纯 `.NET 11`，干净克制**：核心库与存储库均零第三方 NuGet 依赖，不启动常驻守护进程，也不触碰你的 `.git`。

---

## 两个干净的层级

```text
你的应用 / 构建系统 / AI 工作流
   ├── FuFuReFS         -> 目录写时复制、增量同步、并行快速删除、整文件去重仓库
   └── FuFuReFS.Store   -> 多分支快照、实体与逻辑工作区、自动合并与冲突裁决、历史追溯、回收与备份
```

| 程序集 | 适合什么时候直接引入 | 运行环境 |
| --- | --- | --- |
| **`FuFuReFS`** | 只需要高效地克隆目录、增量同步镜像文件夹、对比目录清单或极速删除大目录树。 | Windows（ReFS CoW + NTFS 回退）、Linux（`btrfs` / XFS reflink / `ext4`）、macOS（APFS） |
| **`FuFuReFS.Store`** | 希望像本地版本库一样维护历史代、并发分支、三方合并、免落盘逻辑编辑、高频复用池或增量本地备份。 | 跨平台（`.NET 11`），单向基于 `FuFuReFS` |

---

## 快速上手

环境需要 [.NET 11 SDK](https://dotnet.microsoft.com/)（项目目标框架为 `net11.0`）：

```sh
git clone https://github.com/iron-water/FuFuReFS.git

# 仅使用底层克隆、同步与删树原语：
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj

# 需要分支、快照、逻辑编辑与合并等完整能力：
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Store/FuFuReFS.Store.csproj
```

### 1. 克隆、增量同步与极速删除目录

```csharp
using FuFuReFS;

// 分出一份独立可写副本（在 ReFS / APFS / btrfs / XFS 上自动共享未改内容块）。
var cloned = ReFS.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"文件数: {cloned.Files}, 块克隆字节: {cloned.ClonedBytes}");

// 仅同步变动部分到已有副本，跳过未改动文件并清理失效条目。
var synced = ReFS.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"更新: {synced.Files}, 清理: {synced.DeletedFiles}");

// 并行自底向上删除整棵目录，不误伤符号链接和 Junction 指向的外部目录。
ReFS.DeleteDirectory(@"R:\work-01");
```

### 2. 建立分支、工作区检查点与合并发布

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history");
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");

// 从 main 分出普通可写工作目录，由任意工具自由修改后保存检查点。
using var work = store.Fork("main", @"R:\agent-work");
var startHead = work.Base;
File.WriteAllText(Path.Combine(work.Root, "notes.txt"), "done\n");

var checkpoint = work.Checkpoint();
var published = store.Publish(work, "main", startHead, MergeRules.AutoText);
Console.WriteLine(published.Published
    ? $"已合并发布到 main ({published.Head})"
    : $"检测到并发修改冲突，请基于 {published.Head} 处理");
```

### 3. 不在磁盘建目录，直接在逻辑工作区编辑

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history");
var seed = store.Head("main");

using var session = store.CreateLogicalWorkspace("task-42", seed);
using var changes = session.BeginChanges();
changes.CreateDirectory("notes");
changes.Write("notes/status.txt", "state=ready\n"u8);
changes.EditText("notes/status.txt", "ready", "verified");

var commit = changes.Commit();
foreach (var hit in session.FindText("verified", "notes/*.txt"))
    Console.WriteLine($"{hit.Path} 第 {hit.Line} 行");

// 只有真的要运行外部命令时，才按需落地成真实可写目录：
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## 核心能力一览

- **原生 CoW 优先、全平台平滑回退**：自动利用 ReFS 簇克隆、Linux `FICLONE`、macOS `clonefile`，并在触发 ReFS 单区引用上限或非 CoW 卷时无缝切换为安全物理复制。
- **严谨的链接与隔离边界**：工作区绝不与源目录共享可写硬链接；如确实需要在克隆体内保留源树原有的硬链接组，可选用 `CloneDirectoryFidelity` 安全重建；默认跳过而不穿越外部链接目标。
- **逻辑工作区与可恢复合并会话**：不落盘即可完成文件检索、文本替换、大文件局部修改、统一补丁（`UnifiedPatch`）导入导出，以及支持逐项裁决与跨进程断点续接的 `MergeSession`。
- **完整历史审计、重命名追踪与安全回收**：支持查看提交元信息、按文件真实身份跨重命名追踪 `Blame`、按保留窗口做有界垃圾回收（以及异步延迟释放目录）、以及去重校验的增量本地备份（`LocalBackup`）。
- **高频任务与非 CoW 卷专属优化**：提供可信目录高频复用（`EnableWorkspaceReuse` / `Refork`）、超大目录分页加速（`PagedIndex`），以及专为普通盘节省空间的打包分块工作区（`CompactWorkspace`）。

---

## 清晰的设计边界

为了让库保持简单、可靠、可控，以下行为是有意**不做**的：

- **不是虚拟文件系统或挂盘服务**：不提供 Windows ProjFS 占位符、VHDX 容器、内核驱动或 FUSE 守护进程。
- **不迁移系统权限与备用流**：专注于常规文件内容、稀疏布局、修改时间戳与 Unix 权限位，不复制 Windows ACL 或 NTFS/ReFS 备用数据流（ADS）。
- **假定受控本地存储**：存储目录、基线源目录与工作目录需互不包含，且位于受控安全的本地存储环境。

---

## 深入了解（GitHub Wiki 中英百科）

完整 API 手册、结构与原理图解、选项速查表、实测平台差异与构建打包指南全部收录在 **双语 GitHub Wiki**：

- **[中文百科首页（完整中文文档）](https://github.com/iron-water/FuFuReFS/wiki)**
  - [核心克隆与增量同步](https://github.com/iron-water/FuFuReFS/wiki/Core-Clone-and-Sync) · [分代存储与实体工作区](https://github.com/iron-water/FuFuReFS/wiki/Store-and-Generations) · [逻辑工作区、页索引与紧凑覆盖](https://github.com/iron-water/FuFuReFS/wiki/Logical-Workspaces-and-Compact)
  - [合并、历史追踪与本地备份](https://github.com/iron-water/FuFuReFS/wiki/Merge-History-and-Backup) · [工作区复用、批处理与调优参数](https://github.com/iron-water/FuFuReFS/wiki/Reuse-Batches-and-Tuning) · [平台边界与性能基准](https://github.com/iron-water/FuFuReFS/wiki/Platform-Limits-and-Benchmarks) · [构建、测试与打包](https://github.com/iron-water/FuFuReFS/wiki/Build-and-Test)
- **[English Wiki Hub](https://github.com/iron-water/FuFuReFS/wiki/English)**（完整英文同步文档）

---

## 构建与测试

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release
```

在 Windows 上如需跑完真实的 ReFS 块克隆与 USN 日志验证，只需传入任意已存在的 ReFS 目录（加 `--quota` 还会测试引用上限触发与恢复）：

```powershell
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release -- --refs R:\ --quota
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release -- --refs R:\
```

## 开源许可

基于 [APACHE2.0NC-1.0](LICENSE) 开源（Apache 2.0 条款 + 排除 Anthropic 使用，见 https://github.com/tacticodotai/apache2.0nc）。
