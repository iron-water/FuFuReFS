# FuFuReFS

**Instant, isolated project workspaces and copy-on-write folder cloning for `.NET 11` — without virtual drives, background daemons, or external dependencies.**

Need to spin up ten isolated copies of a large repository so AI coding agents, parallel test runners, or build pipelines can edit and execute code at the same time — without waiting minutes to duplicate gigabytes or filling up your SSD? **FuFuReFS** uses native copy-on-write cloning on Windows ReFS, macOS APFS, and Linux (`btrfs` / XFS), and adds **FuFuReFS.Store** when you want Git-like local branches, snapshots, merging, and in-memory editing without ever calling `git`.

**English** · [简体中文](README.zh-CN.md) · [English Wiki](https://github.com/iron-water/FuFuReFS/wiki/English) · [中文 Wiki](https://github.com/iron-water/FuFuReFS/wiki) · [License](LICENSE)

---

## Why Use FuFuReFS?

- **Real folders when tools expect real folders**: Unlike FUSE or virtual-filesystem placeholders, a checked-out workspace is an ordinary folder on disk. Compilers, shells, linters, and test runners work normally with zero custom driver setup.
- **No wasted disk writes on supported volumes**: Unchanged files share physical storage blocks until either side edits them. On NTFS, `ext4`, or across drives, it automatically falls back to safe byte-for-byte copying so the same code works everywhere.
- **Skip disk folders altogether for code edits**: With `LogicalWorkspace`, you can read, search, edit, patch, diff, and merge files straight inside the snapshot store — and only materialize a real working folder when you actually need to launch an external tool.
- **Pure `.NET 11`, zero dependencies**: Just reference `FuFuReFS` (core cloning & sync) or `FuFuReFS.Store` (snapshots, branches, merges & backups). Nothing shells out to `git.exe` or installs system services.

---

## Two Clean Layers

```text
Your App / Build Runner / AI Agent
   ├── FuFuReFS         -> Fast tree cloning, incremental folder sync, parallel cleanup, whole-file store
   └── FuFuReFS.Store   -> Branches, checkpoints, three-way merges, conflict sessions, blame, GC & backups
```

| Package | Pick this when you want to... | Platforms |
| --- | --- | --- |
| **`FuFuReFS`** | Clone directories with zero-copy block sharing, sync mirror folders incrementally, compare folder manifests, or delete huge trees fast. | Windows (ReFS CoW + NTFS fallback), Linux (`btrfs` / XFS reflink / `ext4`), macOS (APFS) |
| **`FuFuReFS.Store`** | Keep immutable snapshot history, create multiple writable branches or zero-folder logical sessions, merge parallel edits, recycle workspaces rapidly, or run local chunked backups. | Cross-platform (`.NET 11`), builds on `FuFuReFS` |

---

## Quick Start

Add a project reference (requires the [.NET 11 SDK](https://dotnet.microsoft.com/) and `net11.0+`):

```sh
git clone https://github.com/iron-water/FuFuReFS.git

# Core cloning and sync only:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj

# Full snapshots, branching, logical editing and merges:
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS.Store/FuFuReFS.Store.csproj
```

### 1. Clone, sync, and clean up a folder

```csharp
using FuFuReFS;

// Create an independent writable copy (shares storage blocks on ReFS / APFS / btrfs / XFS).
var cloned = ReFS.CloneDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Files: {cloned.Files}, Cloned bytes: {cloned.ClonedBytes}");

// Keep an existing copy up to date without recopying unchanged files.
var synced = ReFS.SyncDirectory(@"R:\baseline", @"R:\work-01");
Console.WriteLine($"Updated: {synced.Files}, Deleted: {synced.DeletedFiles}");

// Fast parallel cleanup that safely skips symlinks and junctions.
ReFS.DeleteDirectory(@"R:\work-01");
```

### 2. Branch, edit in a real folder, checkpoint, and merge

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(@"R:\history");
if (!store.TryHead("main", out _)) store.Initialize("main", @"R:\baseline");

// Fork a normal writable folder from main, edit inside it, and save a checkpoint.
using var work = store.Fork("main", @"R:\agent-work");
var startHead = work.Base;
File.WriteAllText(Path.Combine(work.Root, "notes.txt"), "done\n");

var checkpoint = work.Checkpoint();
var published = store.Publish(work, "main", startHead, MergeRules.AutoText);
Console.WriteLine(published.Published
    ? $"Merged into main at {published.Head}"
    : $"Needs conflict review against {published.Head}");
```

### 3. Edit a branch without creating a folder on disk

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
    Console.WriteLine($"{hit.Path} line {hit.Line}");

// Only materialize real files on disk if an external command needs to run:
string folder = session.GetExecutionRoot(@"R:\exec-42");
```

---

## Core Features at a Glance

- **Copy-on-Write & Smart Fallbacks**: Automatically picks cluster cloning on ReFS, `FICLONE` on Linux, `clonefile` on macOS, and multi-threaded byte copying elsewhere, with safe handling for ReFS clone reference limits.
- **Symlink & Hard-Link Safety**: Preserves links without traversing into external targets, optionally recreates internal hard-link groups cleanly via `CloneDirectoryFidelity`, and never links a workspace back to its source.
- **Logical Workspaces & Interactive Merges**: Edit text, rename/move directories, splice large files, resolve conflicts line-by-line or per path (`MergeSession`), and export/apply standard unified diffs (`UnifiedPatch`).
- **Fast History, Blame & Diffs**: Inspect commit metadata, trace file origins across renames (`FollowRenames`), diff versions quickly, and restore individual files safely.
- **Built for Scale & Reuse**: Reuse trusted physical directories via `EnableWorkspaceReuse` / `Refork` for sequential tasks, speed up huge read/edit workloads with optional binary page indexes, use `CompactWorkspace` to store packed/chunked drafts on non-CoW drives, recycle folders asynchronously with `DestroyDeferred`, and export deduplicated backups with `LocalBackup`.

---

## Honest Boundaries

FuFuReFS intentionally stays focused on reliable local workspace storage:

- **Not a virtual filesystem or daemon**: Does not mount drives, use Windows ProjFS placeholders, or manage VHDX images.
- **No ACL or ADS replication**: Copies file data, modification timestamps, sparseness, and Unix permissions, not Windows ACLs or alternate data streams.
- **Private local storage**: Assumes store and workspace folders live on trusted local storage cleanly separated from each other and from `.git`.

---

## Learn More (GitHub Wiki)

Detailed guides, option tables, platform limits, and architecture notes live in the **bilingual GitHub Wiki**:

- **[English Documentation Hub](https://github.com/iron-water/FuFuReFS/wiki/English)**
  - [Core Cloning & Sync](https://github.com/iron-water/FuFuReFS/wiki/EN-Core-Clone-and-Sync) · [Generational Store & Workspaces](https://github.com/iron-water/FuFuReFS/wiki/EN-Store-and-Generations) · [Logical Workspaces, Page Index & Compact Overlay](https://github.com/iron-water/FuFuReFS/wiki/EN-Logical-Workspaces-and-Compact)
  - [Merging, History & Backups](https://github.com/iron-water/FuFuReFS/wiki/EN-Merge-History-and-Backup) · [Workspace Reuse, Batches & Tuning](https://github.com/iron-water/FuFuReFS/wiki/EN-Reuse-Batches-and-Tuning) · [Platform Limits & Benchmarks](https://github.com/iron-water/FuFuReFS/wiki/EN-Platform-Limits-and-Benchmarks) · [Build & Test](https://github.com/iron-water/FuFuReFS/wiki/EN-Build-and-Test)
- **[中文文档总入口](https://github.com/iron-water/FuFuReFS/wiki)**（完整中文百科指南）

---

## Build & Verify

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet run --project tests/FuFuReFS.Store.Tests --no-build -c Release
```

Pass `-- --refs R:\` on Windows (where `R:\` is an existing directory on a real ReFS volume) to run native block-cloning and USN journal integration checks, or add `--quota` to verify ReFS reference-limit recovery.

## License

Licensed under [APACHE2.0NC-1.0](LICENSE) — Apache 2.0 terms with an Anthropic exclusion (https://github.com/tacticodotai/apache2.0nc).
