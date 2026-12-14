# FuFuReFS

Create independent, writable copies of files or directory trees. On the same Windows ReFS volume, complete clusters can share storage until either copy is changed. On NTFS, across volumes, or on non-Windows systems, `Auto` copies bytes instead. There are no hard links between regular files in the two trees.

适合需要从一份基线创建多个可写副本的构建工具、测试运行器和本地工作区管理器。它是一个 **.NET 8+** 库，不依赖 Git、外部运行时或第三方 NuGet 包，也不会创建、格式化或挂载卷。

[分代工作区示例](tests/FuFuReFS.Store.Tests/Program.cs) · [LayerFS 对照](benchmarks/LayerPair/README.md) · [历史性能数据](benchmarks/Final/summary.csv)

`FuFuReFS.Store` 是可选的高层程序集，提供独立工作区、增量检查点、按代恢复、分支发布、三方合并和回收。仅需文件克隆或同步时，继续只引用 `FuFuReFS`。两个项目均以 .NET 8 为目标。

**升级提示**　本开发版首次打开同平台的 v1 分代库时会原地升级为 v2。先停用旧进程并保留完整副本，旧版无法再打开升级后的库。`MergeRules.ContentMerger` 改用流式回调。GC 默认保留每个受保护根最近 32 层的可还原内容，仍保留可达历史清单。`Fork` 继续返回完整目录，需要提前读取少量文件时可选 `ForkDeferred`。

## Use it

From the parent of your application directory, clone the library alongside it:

```sh
git clone https://github.com/iron-water/FuFuReFS.git
dotnet add MyApp/MyApp.csproj reference FuFuReFS/src/FuFuReFS/FuFuReFS.csproj
```

```csharp
using FuFuReFS;

// Pass an existing source directory and a NEW destination, e.g. R:\base R:\job-42.
var volume = ReFS.Probe(args[0]);
Console.WriteLine($"{volume.FileSystem}: block cloning={volume.SupportsBlockCloning}, Dev Drive={volume.IsDevDrive}");

var result = ReFS.CloneDirectory(args[0], args[1]);
Console.WriteLine($"{result.Files} files; {result.ClonedBytes} bytes cloned, {result.CopiedBytes} bytes copied");

// Incrementally refresh an existing copy (skips unchanged files/links, clones modified files, deletes stale entries).
var synced = ReFS.SyncDirectory(args[0], args[1]);
Console.WriteLine($"updated={synced.Files}, unchanged={synced.UnchangedFiles}, deleted={synced.DeletedFiles}");

// Fast parallel tree cleanup (POSIX delete + read-only safe on Windows; never follows symlinks/junctions).
ReFS.DeleteDirectory(args[1]);
```

Use `ReFS.CloneFile(source, destination)` for a single regular file. All operations take an optional `CancellationToken` and report **actual** cloned and copied bytes, not estimated space saved.

| Mode | Behavior |
| --- | --- |
| `Auto` (default) | Clone eligible ranges on the same ReFS volume. Fall back to bytewise copying on unsupported volumes, or when the filesystem reports an unsupported operation or its block-reference limit. Other I/O errors propagate. |
| `RequireBlockClone` | Require a compatible volume pair; do not silently fall back on a failed clone request. An empty file, a sub-cluster file, or an unaligned tail cannot share a full cluster. |
| `PhysicalCopy` | Explicit reads and writes, even on ReFS. Useful when rotating a heavily referenced baseline. |

### Options and performance tuning

- `SmallFileBytes` defaults to `0`. Files smaller than a cluster always copy physically. A higher threshold trades possible latency savings for extra writes and space. Measure on your tree before changing it.
- `MaxParallelism` (default `min(ProcessorCount, 8)`): bounds concurrent workers for one tree. Directory traversal uses parallel directory ownership with adaptive chunk stealing for large flat directories.
- `PreserveTimestamps` (default `true`): preserve source file last-write timestamps (via `FileBasicInfo` on Windows). Set to `false` for ephemeral copies that do not rely on file mtimes to skip per-file timestamp updates.
- `CopyBufferBytes` (default `1 MiB`): upper bound for per-worker pooled physical copy buffers; large physical copies also preallocate space on Windows.
- `ReferenceLimitFallbacks` counts files physically recopied after Windows error 347. A Windows Dev Drive is **not** required for plain ReFS block cloning. `ReFS.Probe` caches immutable volume capabilities keyed by mounted volume GUID and serial number so remounts or reformats are reflected immediately.

## Paths and links

- For `CloneDirectory`, the destination's parent must exist, the destination itself must **not** exist, and directory trees must not overlap. For `SyncDirectory`, an absent destination is created and cloned; an existing destination is mirrored in place without following reparse points. Use real paths for the roots, not symlinks or junction ancestors. For a consistent copy, keep the source stable and the destination exclusively owned while cloning.
- Directory cloning and syncing preserve symbolic links and Windows junctions rather than walking into their targets. Absolute links inside the source tree are mapped to the destination, internal relative links stay relative, and external targets stay external. On Windows, creating symbolic links may require Developer Mode or a privilege; junctions do not.
- For a staged copy, set `Links = new LinkMapping(sourceRoot, eventualDestinationRoot)`. For an already moved tree, `ReFS.RebaseLinksAfterMove(newRoot, previousRoot)` retargets its internal absolute links in parallel without following them. Rebasing is in-place, not a transaction.
- `ReFS.DeleteDirectory(path)` deletes trees bottom-up in parallel (using Windows POSIX delete semantics with `IGNORE_READONLY_ATTRIBUTE` where supported) without following symlinks or junctions.
- A copy is visible while being built. On failure or cancellation, `CloneDirectory` cleans up the output it created; for atomic publication, clone to a new sibling and rename it when done. An abrupt process exit can leave that unpublished output for the caller to reclaim.
- This is not a filesystem snapshot or backup tool. It preserves regular-file data, sparseness, and modification times, and Unix file modes on Unix. It does not replicate ACLs, alternate data streams, hard-link topology, or all directory metadata. Directory symlinks pointing outside the tree still grant access to their external targets.

## Partial clones, tracked syncs, and verification

### Filters and partial clones

- `Include` and `Exclude` are patterns relative to the source root of `CloneDirectory`. An empty `Include` selects everything, `Exclude` wins over `Include`, and excluded subtrees are never opened.
- Patterns support `*` and `?` within a segment and `**` across segments. Literal directory names select their descendants. A wildcard can leave an empty parent directory when no descendant matches.
- `ReFS.MaterializeSubtree` adds a missing directory to an existing partial clone. Keep the original baseline stable. Internal links can dangle until their targets are materialized. `SyncDirectory` mirrors the whole tree and rejects filters.

```csharp
ReFS.CloneDirectory(source, partialCopy, new() { Include = ["src/**"], Exclude = ["**/obj/**"] });
ReFS.MaterializeSubtree(source, partialCopy, "docs");
```

### Reusing a tracker on one ReFS volume

```csharp
var options = new CloneOptions { Tracker = new SyncTracker() };
var first = ReFS.SyncDirectory(source, mirror, options);   // initial scan plus verified baseline
var next = ReFS.SyncDirectory(source, mirror, options);    // journal-accelerated mirror
if (next.Tracking is { } t) Console.WriteLine($"{t.Incremental} {t.DirectoriesRechecked} {t.FallbackReason}");
```

Reuse one tracker per mirror. Close writers, hold the source stable and own the destination exclusively during every sync. The first sync establishes a verified baseline and indexes file and parent IDs on both sides in memory. An ordinary edit to a known file selects that name, including edits made only to the destination. New names, deletions and renames can require verifying the immediate members of the parent. `DirectoriesScanned` counts affected directories even for direct lookups. Unchanged counts cover only entries visited.

Use `new SyncTracker { UseJournalNames = true }` to try a read-only volume handle on Windows. When permitted, journal names narrow which files get compared after file creation, deletion or renaming. Directory metadata is still enumerated. Access failure falls back to the ordinary reader or a verified pass. `Tracking.UsedNamedJournal`, `TargetedFiles` and `ParentRescans` report the selected path, distinct name candidates and whole-parent checks. No elevation is requested automatically.

A restart, `Reset()`, changed roots, changed link mapping, directory topology changes and journal gaps trigger a full verified pass. `Tracking.FallbackReason` also reports unsupported volumes or unavailable journal access. `ReFS.GetUsnCursor` and `ReFS.ReadUsnChanges` expose the lower-level ReFS volume journal using file IDs. These APIs can throw if continuity is lost or access is denied. No API creates or resizes a journal.

### Timings and content verification

- `CollectTimings = true` fills `report.Timings` on clone and sync reports with wall time and accumulated worker time per phase. Leave it off on the throughput path.
- `VerifyContents = true` compares equal-length files byte for byte before skipping them, catching same-size edits that timestamps miss. It costs a full read of the candidates and is the safe choice for a verified mirror.

### Comparing tree states

```csharp
var baseline = ReFS.CaptureManifest(root, hashContents: true); // keep the tree stable; links are not followed
// ... copy, sync, or change files in place
foreach (var change in baseline.CompareDirectory(root)) Console.WriteLine(change);
```

`CaptureManifest(hashContents: true)` reads all regular-file data, so the tree must stay stable while it runs. `CompareDirectory` captures the current state of the given root and diffs it against the manifest without following links.

Use `manifest.Save(stream)` and `TreeManifest.Load(stream)` for same-platform persistence. `manifest.Compare(other)` skips identical directory hashes and ignores file IDs when comparing independently cloned trees. The default metadata-only mode cannot identify same-length, same-mtime edits.

## Baselines and content storage

Use private, trusted directories for rotation and store state. Keep them separate from the source and output trees.

```csharp
var pool = new RotatingCloneSource(immutableFile, privateState, rotateAfter: 8000);
var copy = pool.CloneTo(newFile);
Console.WriteLine($"rotated={copy.Rotated} physical rotation bytes={copy.RotationBytes}");

ReFS.SealDirectory(source, externalStateFile);
try { ReFS.CloneDirectory(source, newDirectory); }
finally { ReFS.UnsealDirectory(source, externalStateFile); }

var store = new ContentStore(emptyOrExistingStoreDirectory);
string id = store.Import(source);
var report = store.Materialize(id, newWorkspace, new() { VerifyContents = true });
var counts = store.GetReferenceCounts();
// Only retire a manifest once all consumers have released the ID.
store.Remove(id);
long deletedBlobs = store.CollectGarbage();
```

- `RotatingCloneSource` assumes its original file remains immutable. It persists a reservation count across runs. At the threshold it verifies and publishes a physical replica. Counts are hints. Deletes, partial writes and outside clones change actual sharing. Keep `Auto` to recover from Windows error 347.
- Sealing records the writable regular files in a new trusted file outside the tree before marking them read-only. Keep the recovery file for unsealing after interruption. This prevents accidental writes only. Deletion, renaming, clearing attributes and writes through other hard links are outside the guarantee. No ACLs are changed. File attributes can also affect other hard links to the same file.
- `ContentStore` uses whole-file SHA-256, a versioned manifest and a private object directory. Import requires a stable source. An identical manifest ID represents one retained root even after repeated imports. GC marks all retained manifests before deleting unreferenced objects. Imports, manifest loads, verification, materializations and GC use an exclusive lock with a bounded wait. An interrupted import may leave unreachable blobs for GC. Keep the store private and unmodified by other programs.
- Use the same ReFS volume for block sharing. Across volumes and on unsupported filesystems `Auto` copies bytes. `VerifyContents` on materialization checks blob hashes. `Rotations` and `RotationBytes` on the clone report track additional physical replicas separately. Materialization accepts `Include` and `Exclude` with the same pattern and link semantics as `CloneDirectory`. It rejects custom link mappings and sync trackers.

### Reading a stored tree without materializing it

```csharp
var view = store.OpenTree(id);
Console.WriteLine($"{view.Manifest.FileCount} files, {view.Manifest.LogicalBytes} bytes");
var metadata = view.Manifest.GetEntry("src/main.cs");
using (Stream input = view.OpenRead("src/main.cs"))
    Console.WriteLine(input.Length);
view.Materialize(newPartialWorkspace, new() { Include = ["src/**"] });
long distinctVerified = store.Verify(id);
```

Open the view before retiring the manifest. `OpenTree` loads and validates the entire manifest once. `GetEntry` uses the in-memory directory index. `DirectoryCount` excludes the tree root, `LinkCount` counts link entries, and `LogicalBytes` counts every regular file including duplicates. `OpenRead` opens regular files as read-only streams and rejects links. The view holds no GC lease or exclusive store lock. Retain its ID while in use. An already opened stream stays readable if its object is unlinked. `Verify` rehashes the primary objects and their active replicas, independent of the fast path for opening streams.

See the [large-tree measurements](benchmarks/Scale/results/) and [reproducible benchmark](benchmarks/Scale/README.md).

### Optional workspace cleanup and reuse

`workspace.Destroy()` remains synchronous. With all writers stopped, `workspace.DestroyDeferred()` frees an owned path by renaming it into a private store directory. Check `Queued` and `Reason` for synchronous fallback or detachment. `await store.DrainReclaimsAsync()` returns outstanding errors. Reopening the store resumes queued work. `MaxPendingReclaims` and `MaxPendingReclaimBytes` limit admission by count and logical size. An attached directory stays with its owner.

For trusted tasks that close every handle before returning a lease, set `WarmPoolOptions.AutoRefill = false` and call `lease.ReturnForReuse()` to discard local edits. A false result means the tree was discarded. Loss of journal continuity, unexpected names and unsupported changes force disposal. This optimization requires a trusted private pool and provides no security boundary. Ordinary lease disposal still leaves the workspace in place.

## Build and verify

```sh
dotnet build FuFuReFS.sln -c Release -warnaserror
dotnet run --project tests/FuFuReFS.Tests --no-build -c Release
dotnet pack src/FuFuReFS --no-build -c Release -o artifacts
```

Portable tests explicitly report skipped hardware checks. On Windows, pass an existing directory on a real ReFS volume to require a native test. Add `--quota` to keep 10,000 tiny clones alive and exercise the reference-limit fallback:

```powershell
dotnet run --project tests/FuFuReFS.Tests -c Release -- --refs R:\ --quota
```

The tests create their own random child directories; they do not provision a disk. Licensed under [MIT](LICENSE).
