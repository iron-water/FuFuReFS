# FuFuReFS

Create independent, writable copies of files or directory trees. On the same Windows ReFS volume, complete clusters can share storage until either copy is changed. On Linux (btrfs, XFS with reflink, bcachefs, OCFS2) and macOS APFS, `FICLONE` and `clonefile` share a whole file instead. On NTFS, across volumes, on other filesystems, or when the platform reports no native clone, `Auto` copies bytes. The source and the copy never share writable hard links. `CloneDirectoryFidelity` can recreate hard-link groups within the copy.

适合需要从一份基线创建多个可写副本的构建工具、测试运行器和本地工作区管理器。它是一个 **.NET 11** 库，不依赖 Git、外部运行时或第三方 NuGet 包，也不会创建、格式化或挂载卷。

[分代工作区示例](tests/FuFuReFS.Store.Tests/Program.cs) · [LayerFS 对照](benchmarks/LayerPair/README.md) · [历史性能数据](benchmarks/Final/summary.csv)

`FuFuReFS.Store` 是可选的高层程序集，提供独立工作区、增量检查点、按代恢复、分支发布、三方合并和回收。仅需文件克隆或同步时，继续只引用 `FuFuReFS`。两个项目均只提供 `net11.0` 目标。使用旧版 .NET 的应用需要先升级目标框架，才能引用此版本。

**升级提示**　本开发版首次打开同平台的 v1 分代库时会原地升级为 v2。先停用旧进程并保留完整副本，旧版无法再打开升级后的库。`MergeRules.ContentMerger` 改用流式回调。GC 默认保留每个受保护根最近 32 层的可还原内容，仍保留可达历史清单。`Fork` 继续返回完整目录，需要提前读取少量文件时可选 `ForkDeferred`。

## Use it

Use the .NET 11 SDK and an application targeting `net11.0` or later. From the parent of your application directory, clone the library alongside it:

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
| `Auto` (default) | Clone eligible ranges on the same ReFS volume, or the whole file on Linux and macOS. Fall back to bytewise copying on unsupported volumes or filesystems, or when the filesystem reports an unsupported operation or its block-reference limit. Other I/O errors propagate. |
| `RequireBlockClone` | Require a compatible volume pair; do not silently fall back on a failed clone request. On Windows an empty file, a sub-cluster file, or an unaligned tail cannot share a full cluster. On Linux and macOS an empty file or one below the threshold copies physically, and a clone covers the whole file including any tail. |
| `PhysicalCopy` | Explicit reads and writes, even on ReFS. Useful when rotating a heavily referenced baseline. |

### Options and performance tuning

- `SmallFileBytes` defaults to `0`. Files smaller than a cluster always copy physically; on Linux and macOS the threshold is `max(cluster, SmallFileBytes)`, and a file at or above it is cloned as a whole. A higher threshold trades possible latency savings for extra writes and space. Measure on your tree before changing it.
- `MaxParallelism` (default `min(ProcessorCount, 8)`): bounds concurrent workers for one tree. Directory traversal uses parallel directory ownership with adaptive chunk stealing for large flat directories.
- `PreserveTimestamps` (default `true`): preserve source file last-write timestamps (via `FileBasicInfo` on Windows). Set to `false` for ephemeral copies that do not rely on file mtimes to skip per-file timestamp updates.
- `CopyBufferBytes` (default `1 MiB`): upper bound for per-worker pooled physical copy buffers; large physical copies also preallocate space on Windows.
- `ReferenceLimitFallbacks` counts files physically recopied after Windows error 347. A Windows Dev Drive is **not** required for plain ReFS block cloning. `ReFS.Probe` caches immutable volume capabilities keyed by mounted volume GUID and serial number so remounts or reformats are reflected immediately. On Linux and macOS it reports the filesystem name, a volume identifier and the block size, and reads them on every call.

## Paths and links

- For `CloneDirectory`, the destination's parent must exist, the destination itself must **not** exist, and directory trees must not overlap. For `SyncDirectory`, an absent destination is created and cloned; an existing destination is mirrored in place without following reparse points. Use real paths for the roots, not symlinks or junction ancestors. For a consistent copy, keep the source stable and the destination exclusively owned while cloning.
- Directory cloning and syncing preserve symbolic links and Windows junctions rather than walking into their targets. Absolute links inside the source tree are mapped to the destination, internal relative links stay relative, and external targets stay external. On Windows, creating symbolic links may require Developer Mode or a privilege; junctions do not.
- For a staged copy, set `Links = new LinkMapping(sourceRoot, eventualDestinationRoot)`. For an already moved tree, `ReFS.RebaseLinksAfterMove(newRoot, previousRoot)` retargets its internal absolute links in parallel without following them. Rebasing is in-place, not a transaction.
- `ReFS.DeleteDirectory(path)` deletes trees bottom-up in parallel (using Windows POSIX delete semantics with `IGNORE_READONLY_ATTRIBUTE` where supported) without following symlinks or junctions.
- A copy is visible while being built. On failure or cancellation, `CloneDirectory` cleans up the output it created; for atomic publication, clone to a new sibling and rename it when done. An abrupt process exit can leave that unpublished output for the caller to reclaim.
- This is not a filesystem snapshot or backup tool. It preserves regular-file data, sparseness, and modification times, and Unix file modes on Unix. It does not replicate ACLs or alternate data streams, and it leaves hard-link topology and directory metadata at the plain copy result unless [opt-in fidelity](#opt-in-fidelity) is used. Directory symlinks pointing outside the tree still grant access to their external targets.

### Opt-in fidelity

```csharp
var report = ReFS.CloneDirectoryFidelity(source, destination,
    fidelity: new FidelityOptions { HardLinks = FidelityHardLinks.Preserve });
Console.WriteLine($"{report.CloneResult.Files} files; {report.HardLinkGroups} groups, " +
    $"{report.HardLinksCreated} links, {report.HardLinkCopiesKept} copies kept");
```

- `CloneDirectoryFidelity` runs `CloneDirectory` with the same `CloneOptions`, then restores what a plain clone does not carry: the source hard-link groups **inside this call's destination**, source directory last-write times and Unix directory modes. It never links a copy to the source or to another clone, never links across two calls, and never follows a link while scanning, linking or restoring metadata. Every created link is verified through the platform file identity, and a member is replaced through a temporary name in its own directory, so a failed link leaves the entry in place.
- `FidelityHardLinks.Ignore` reads no identities and leaves every file independent. `Preserve` (default) keeps independent copies instead of failing and counts them: `HardLinkCopiesKept` for a link that could not be created or a group whose member changed length or timestamp after cloning, `HardLinkIdentityFailures` for an unreadable identity, `HardLinkUnavailableReason` when the platform reports no identities at all. `Require` fails the whole call in those cases. `HardLinkGroups` counts source groups with at least two members in the finished copy, `HardLinksCreated` the members that now share one file; a created link that does not verify as the anchor identity fails the call. `Include`, `Exclude`, `Policy` and `ManifestSink` keep their `CloneDirectory` meaning: a member pruned by a filter is simply not part of the copy.
- `PreserveDirectoryTimestamps` (default true, and still requiring `CloneOptions.PreserveTimestamps`) and `PreserveDirectoryModes` (Unix only) restore directory metadata deepest first and never through a cloned link; writing an entry updates its directory, so this runs after the last copy.
- Keep the source stable and the destination exclusively owned, as for `CloneDirectory`. On failure or cancellation the call removes the output it created, including a partially restored read-only directory mode. A process exit leaves that unpublished output for the caller. The report is not a transaction and counts only what this call verified.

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

Persist the entire `UsnCursor`, including `MaximumSize`. ReFS can restart numbering on resize **without changing the journal ID**. A missing or changed capacity invalidates the cursor, including old v2 workspace cursors: by default the next checkpoint hashes the tree and establishes a fresh baseline. Capacity is not an epoch. After an external journal reset, even at the same size, drop active trackers and pools and rebuild stored baselines. `ReadUsnChanges` materializes at most one million records. `StoreOptions.JournalScanLimit` separately bounds each streaming workspace scan and registered reuse window (default 8,000,000 records). A smaller limit reduces worst-case scan time but increases fallback frequency. It does not reserve memory for that many records.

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
- Use the same volume for block sharing: ReFS on Windows, or a filesystem `ReFS.Probe` reports as clone-capable on Linux and macOS. Across volumes and on unsupported filesystems `Auto` copies bytes. `VerifyContents` on materialization checks blob hashes. `Rotations` and `RotationBytes` on the clone report track additional physical replicas separately. Materialization accepts `Include` and `Exclude` with the same pattern and link semantics as `CloneDirectory`. It rejects custom link mappings and sync trackers.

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

### Edit a branch without creating a working directory

Reference `src/FuFuReFS.Store/FuFuReFS.Store.csproj`. The following example uses a new store, an existing source directory without a `notes` entry and a new execution path. Keep the three locations separate.

```csharp
using FuFuReFS.Store;

var store = SnapshotStore.Open(args[0]);
var seed = store.Initialize("main", args[1]);
using var task = store.CreateLogicalWorkspace("job-42", seed);
using var changes = task.BeginChanges();
changes.CreateDirectory("notes");
changes.Write("notes/draft.txt", "state=pending\n"u8);
changes.Copy("notes/draft.txt", "notes/original.txt");
changes.EditText("notes/draft.txt", "pending", "ready");
changes.Move("notes/draft.txt", "notes/status.txt");
var result = changes.Commit();
if (!result.Published)
{
    Console.WriteLine($"Branch advanced to {result.Head}. Review changes before retrying.");
    return;
}

foreach (var hit in task.FindText("ready", "notes/*.txt"))
    Console.WriteLine($"{hit.Path} ({hit.Line}, {hit.Column})");

// Only request a directory when an external tool needs ordinary files.
string root = task.GetExecutionRoot(args[2]);
File.AppendAllText(Path.Combine(root, "notes", "status.txt"), "checked\n");
var published = task.PublishExecution();
if (published.Published && published.WorkspaceUpdateError == null)
    task.DiscardExecution();
else
    Console.WriteLine($"Review the checkpoint in {root} against {published.Head}.");
```

`OpenLogicalWorkspace(branch)` observes an existing branch. Each session has a single writer. `Stat`, `ListDirectory`, `Glob`, `Manifest`, `OpenRead`, `VisitFiles` and `FindText` see the last observed commit. Call `Refresh()` to observe another writer. `FindText` returns the first literal hit on each matching line, up to 100 by default, with one-based line and UTF-16 column numbers. It skips links, invalid UTF-8, NUL-containing files and files over the byte limit (default 4 MiB). Use `VisitFiles` to stream multiple files under one index validation.

- `store.BeginChanges(branch, expectedHead)` also works without a session. The batch copies input bytes and checks operations in order at `Commit()`. Use exact names of tracked regular files and directories. Create parents first. Moves and default copies require absent destinations. `Copy(from, to, overwrite: true)` permits replacing another regular file. Directory operations reject links and protected descendants. Pass `recursive: true` to `Delete` for a nonempty directory.
- A commit consumes the batch, including on cancellation, failure or conflict. A stale head returns `Published == false` with the observed branch head. Review the changes and create a fresh batch. An empty batch or a verified identical overwrite can succeed with the same head. A branch persists until explicitly retired with `DeleteBranch`. An old observation alone cannot keep historical content alive through collection.
- `EditText` requires one exact UTF-8 match and defaults to a 4 MiB input limit. `ReplaceRange(path, offset, removeLength, replacement)` uses zero-based byte offsets in the current batch. It streams retained source bytes and can clone aligned ReFS clusters. The source, including removed bytes, and the flushed staged result still undergo full SHA-256 checks. Input buffers count toward memory use. Loading a cold index, moving a directory or compacting a revision can still touch the whole namespace.
- `GetExecutionRoot` returns a complete writable directory. Repeating the same path preserves pending edits. Logical reads and edits resume after `DiscardExecution()`. Stop writers before `PublishExecution()`, which checkpoints and keeps the directory open even on a conflict. Check both `Published` and `WorkspaceUpdateError`. `TakeWorkspace()` ends the session and transfers ownership for explicit recovery or merge. Disposing the session releases its lease and leaves outstanding files recoverable with `OpenWorkspace`.
- For sequential trusted tasks, enable [workspace reuse](#optional-workspace-cleanup-and-reuse) before acquiring the directory. Once all processes and handles are closed, `ReforkExecution()` discards unpublished edits and hands the same path to the next task at the current branch head. See the [workspace benchmark](benchmarks/WorkspaceReuse/README.md) for costs including cleanup.

### Working view, concurrent edits and publication

`CurrentManifest`, `OpenCurrentRead`, `ReadBytes`, `ReadLines`, `ListDirectoryPage`, `GlobPage` and `Grep` work both before and after materialization. They switch to the **working files**, not the last checkpoint. Stop external writers first. Physical queries may need a full scan. Use the returned `Next` cursor with the same query and snapshot; restart if either changes. Grep supports literal or timed regex matching, multiline searches, context, file and page budgets, and skipped-file counters. A byte budget stops between files and permits one file for progress.

- `WriteCurrent(path, input)` publishes via strict CAS in logical mode (throws `WorkspacePublishConflictException` on a race); in a working directory it replaces one tracked file by rename, without publishing. `PublishAndRelease()` returns to logical mode on success; a conflict keeps the live directory. Check `WorkspaceUpdateError` separately. A workspace is not a security boundary. Keep directories private, quiescent and free of concurrent path substitution.
- `WriteStream` and `AppendStream` consume from the current position to EOF at queue time, without closing the input. Budget temporary disk for delete-on-close spools until commit or disposal. `EditAll` replaces non-overlapping UTF-8 occurrences. `ReplaceLines` selects inclusive 1-based lines **including** their terminators. Supply the desired new terminators.
- `Commit()` always checks the full branch head. Opt in to `CommitIfUnchanged()` for disjoint edits. It compares affected names, sources, destinations, ancestor directories, affected subtrees and additional `RequireUnchanged(path)` dependencies with the original generation. Independent sibling writes can proceed. This is a state comparison, not an event log. A conflict or exhausted retry budget consumes the batch. Pin historical inputs when needed.
- `store.MergeBranches(source, destination, expectedHead, expectedSource: reviewedId)` publishes without a working directory. **Ours is the destination**, theirs the source. Use `expectedSource` to constrain a reviewed tip. Fast-forward, already-contained and three-way cases are distinguished by ancestry. Conflicting plans do not advance a branch. Content callbacks run outside the branch locks. Both tips are checked again before publication.

### Merge rules, conflict sessions, patches and identity

```csharp
var rules = MergeRules.Parse("docs/** => ours\n**/*.txt => content-merge\n** => conflict\n");
Console.WriteLine(rules.ExportText());                                         // canonical, order-preserving rule text
var receipt = rules.MatchWithReceipt("docs/guide.md");                         // winning rule index, strategy, rules inspected

var session = MergeSession.Open(store, "feature", "main", expectedHead, expectedSource, rules);
foreach (var conflict in session.Conflicts) Console.WriteLine($"{conflict.RelativePath}: {conflict.Detail}");
session.Resolve("assets/logo.bin", MergeSessionAction.Theirs);
session.ResolveContent("notes/draft.txt", "state=ready\n"u8);
using (var state = File.Create(privateSessionFile)) session.Save(state);
using var saved = File.OpenRead(privateSessionFile);
var resumed = MergeSession.Restore(store, saved);
var published = resumed.Apply(TextMerge.Merge);
if (!published.Published) Console.WriteLine($"Review the plan against {published.Head} before retrying.");

string diff = store.ExportUnifiedPatch(from, to, new UnifiedPatchExportOptions { ContextLines = 3 });
var preview = store.PreviewUnifiedPatch("main", store.Head("main"), diff);
var applied = store.ApplyUnifiedPatch("main", preview.ExpectedHead, diff);
```

- `MergeRules.Parse` and `TryParse` read explicitly supplied `pattern => strategy` lines in order: blank lines and `#` comments are ignored, the first matching rule decides the path, and unknown strategies, invalid patterns, external-style directives or exceeded `MergeRuleTextOptions` bounds fail with `InvalidDataException` instead of being interpreted. Nothing is auto-loaded or executed and the parsed rules carry no callback. `ExportText` writes canonical text that parses back to the same table and refuses a pattern it cannot represent. `MatchWithReceipt` reports the winning rule index, pattern, strategy and how many rules were evaluated. `MergeRules.AutoText` is the ready-made line-merge rule set bound to `TextMerge.Merge`; `TextMerge.Preview` shows merged text and conflicts without writing.
- `MergeSession` plans the same three-way classification as `MergeBranches`, bound to both tips, and lets the caller resolve one **literal** conflict or pending content merge at a time with `Ours`, `Theirs` or explicit `Content` bytes. A resolution never becomes a rule: it cannot act as a glob, cover a sibling or subtree, or override an automatic result, and a resolution that the merged tree cannot hold is rejected and not recorded. Every resolution and publication re-verifies both tips and re-plans against the store, so a moved tip or a changed path policy fails closed. `Apply(contentMerger)` publishes nothing while a conflict remains, while a content path has no merger, while the merger declines a path or while a tip moved; the result then reports the observed head, and the session stays open for `Unresolve`, `Reset`, export or retry. `Abandon` publishes nothing and closes the session. Only one session can publish a merge; a second one loses the compare-and-swap.
- `Export` / `Save` / `MergeSession.LoadState` / `Restore` move a session across processes. The state carries both branch names, both bound tips, the merge base, the declarative rules with `MaxContentBytes` and `AuditMetadata`, and the resolutions (explicit content is base64 and re-verified against `Length` and `Sha256`); it never carries a delegate, so pass the content merger to `Apply` again. A restore rejects an unknown version, a duplicate or non-canonical path, a path already decided by the planner, a baseline that disagrees with the store, or content that does not match its digest.
- `TextMerge.Merge` is a bounded three-way line merge (8 MiB and 50,000 lines per version) that writes no bytes until the whole output is conflict-free: non-text input, ambiguous overlaps and exhausted budgets become conflicts, and `TextMerge.Preview` shows the merged text with marked conflicts, or throws `InvalidDataException` for that input. `UnifiedPatch.Parse` reads a unified patch; `store.ExportUnifiedPatch(from, to, ...)` renders the changed mutable tracked text files of one path or of the whole tree. `PreviewUnifiedPatch` checks a patch against `expectedHead` and reports every file change plus the branch's `ObservedHead` without writing anything; `ApplyUnifiedPatch` validates context, removed lines, hunk coordinates, line counts, BOM characters and no-newline markers exactly at `expectedHead` before staging one `ChangeSet`: a stale head returns `Published == false` without rebasing, a rejected patch stages nothing, and `UnifiedPatchPreview.HeadMatches` says whether the reviewed head is still current. Export skips untracked and snapshot-only entries, but an oversized, non-UTF-8 or non-file change, and an explicitly requested path that cannot be exported, raise instead of being omitted. The option records bound patch, file, line, total and diff sizes.
- `GetLogicalId(generation, path)` returns the generation-independent identity of a tracked entry; `TraceIdentity(generation, path, limit)` walks first parents through explicit renames and stops at creation or truncated history. Identity survives edits, moves and storage compaction, not copies. Entries written by older builds keep a path-derived seed until an identity-aware writer touches them, and a rename that no generation recorded cannot be inferred. Merge planning follows explicit moves by identity, never by a matching content hash; a move against a deletion, replacement, divergent move, policy, link or occupied path becomes a conflict with its reason instead of a guess.
- `CommitMetadata` (`Caller`, `Message`, `Origin`, `CorrelationId`) is optional audit data in a generation manifest: `ChangeSet.Metadata`, `Workspace.Checkpoint(ct, metadata)`, `MergeRules.AuditMetadata` and the batch options attach it; lengths and characters are validated strictly and an empty record is refused. `GetCommitMetadata`, `GetCommitStatistics`, `GetCommit` and `ListCommits` read it back. Statistics are recomputed from manifests, not stored: they count entries by manifest identity, read manifests only, and report `Complete == false` with zero counts when a manifest on the chain is missing. `ListCommits` walks first logical parents newest first with bounded pages, `Resume`, filters and `IncludeUnannotated`.

### History, diagnostics and local backup

`ListGenerations`, `GetFileHistory`, `GetFileContents`, `DiffLogical`, `DiffFile`, `GetFileBlame` and `RestoreFile` operate on stored generations. Blame follows a path, not inferred renames, and reports unverifiable boundaries instead of inventing origins. `RestoreFile(branch, expectedHead, path, from)` restores a tracked regular file or its absence with a strict head check. It reuses a verified immutable owner; an expired generation is not a restore source.

Inspect `ListBranches()`, `ListWorkspaces()`, `InspectRetention()`, `InspectRecovery()`, `MeasurePayloads()` and `CheckIntegrity()` before maintenance. Use `CollectGarbage(new() { DryRun = true })` to preview collection. File lengths, distinct content bytes and stored owner bytes are **not** physical disk allocation on a CoW filesystem.

```csharp
var forecast = store.ForecastGarbage(new() { BudgetBytes = budget });
Console.WriteLine($"{forecast.ReclaimableBytes} reclaimable; {forecast.ShortfallBytes} still over the target");
foreach (var batch in forecast.PlanBatches(maxDeletes: 2_000, maxBytes: 1L << 30))
    Console.WriteLine($"{batch.RetentionSteps} retention steps, {batch.Deletes} deletions, {batch.Bytes} bytes reclaimed");

var sweep = store.CollectGarbage(new()
{
    BudgetBytes = budget,
    MaxDeletes = 2_000,
    MaxReclaimedBytes = 1L << 30,
    TimeBudget = TimeSpan.FromSeconds(5),
    DeferredRetire = true,
});
if (!sweep.Complete) Console.WriteLine($"{sweep.PendingRetentionSteps} retention steps, {sweep.PendingDeletes} deletions pending");
```

- `MaxDeletes` caps `RetentionSteps + Deleted` per call. Each closed binding removal, history cut, expiration, payload deletion or directory retirement counts as one step. `TimeBudget` and `MaxReclaimedBytes` are soft limits. Each call marks and scans the store in full, then allows at least one eligible step. A single object can exceed the byte limit. `DeferredRetire` offers directories to the resumable queue used by `DestroyDeferred` and falls back to synchronous deletion if admission fails.
- A positive `BudgetBytes` gates the entire operation. A store already within budget reports `Complete` and leaves history and bindings intact, even with `CurrentOnly`. Check `PendingRetentionSteps`, `PendingDeletes` and `PendingBytes` for deferred work. Use a zero target for unconditional maintenance.
- `ForecastGarbage(options)` takes the same exclusive GC lock as collection. It leaves roots and payloads unchanged. `GcForecast` reports generation sizes, eligible actions and any shortfall against the target. `PlanBatches(maxDeletes, maxBytes)` includes retention steps, but omits time limits and changes in metadata size. A later checkpoint, pin or binding change can invalidate the forecast.

```csharp
var saved = store.BackupTo(privateBackupDirectory);
LocalBackup.Verify(privateBackupDirectory, saved.SnapshotId);
LocalBackup.Restore(privateBackupDirectory, saved.SnapshotId, newStoreDirectory);
var restored = SnapshotStore.Open(newStoreDirectory);
```

Use private, disjoint directories and restore on the same platform into a **nonexistent** destination. Backups cover reachable Store data, not uncheckpointed working edits, ACLs or alternate streams. Original working paths are not rebound: otherwise unprotected working tips become recovery pins. Release these explicitly after recovery. The exclusive export rescans referenced data; incrementality means duplicate chunks are not rewritten, not zero reread cost. `LocalBackup.List` enumerates snapshots. `LocalBackup.Collect(root, keepSnapshots)` retires every snapshot outside the explicit keep set; omitting it keeps all snapshots.

```csharp
var incremental = store.BackupTo(privateBackupDirectory, LocalBackupOptions.Incremental);
Console.WriteLine($"{incremental.ReusedObjects} reused, {incremental.ReadObjects} read, {incremental.RejectedObjects} rejected");
```

The default export is strict: every metadata file and every planned payload is opened, hashed and chunked from its source. `LocalBackupOptions.Incremental` (`ReuseVerifiedObjects`) opts in to skipping the source read for an immutable generation owner that an earlier snapshot in the same backup root already exported at the same restore path, digest, length, timestamp and attributes. Metadata is always read and chunked. Before a receipt is reused, its recipe, every chunk, the Merkle root and the whole-file SHA-256 are verified through the chunk store; a candidate that fails is counted in `RejectedObjects` and never reused, and the export instead reads the source and fails rather than publish a snapshot that references the damaged object. Reuse trusts that generation owner payloads stay immutable while the exclusive store lease is held: a direct edit that also preserves size, timestamp and attributes is caught by the strict default export, not by reuse. Previous snapshot manifests are treated as untrusted input and fully validated. No new on-disk state is written, so `List`, `Verify`, `Restore`, `Collect` and older readers are unchanged.

The standalone `ChunkStore` uses content-defined 64 KiB–1 MiB chunks, ordered Merkle roots and the SHA-256 of the original byte stream. Keep `Put` receipts durably. `CopyTo` verifies chunks, tree and full digest; use staging if partial output is unacceptable. Serialize root publication and `Collect(keep)` under your own lock. Checksums detect corruption, not malicious replacement of every root. This layer backs local backups and does not replace v2 online file owners or change ReFS block cloning.

### Optional small-file sharing in SnapshotStore

```csharp
var store = SnapshotStore.Open(privateStoreDirectory, new StoreOptions
{
    SharedSmallFileEntries = 16_384,      // default 0: disabled
    SharedSmallFileReadBytes = 4L << 20,  // per Apply; 0 keeps deduplication but disables shared reads
    ShareWholeFiles = true,               // extend the bounded owner catalog to every file size
});
```

Use this for repeated content, not just short files. `Initialize` and workspace checkpoints can reuse the same immutable v2 payload for files shorter than 4096 bytes. SHA-256 owner hints are bounded per instance and per capture. The instance catalog admits new digests by evicting the oldest entry when full. A stored candidate is checked again; a missing or stale hint is a miss. Aliased live files get a second content check; newly written owners are read back as usual. Sharing replaces the speculative initial-import pipeline. For mostly unique files keep it off.

`ShareWholeFiles` lifts the 4096-byte limit and also deduplicates `ChangeSet` outputs; without an explicit `SharedSmallFileEntries` budget it admits 65,536 entries per store instance and capture. A larger catalog means more verification work: a stored candidate or persisted hint is reopened and hashed in full before it is shared, and a duplicate live file is checked again. The catalog stays a hint: durable owners remain the only reference, and GC and backup follow the owners.

Existing aliases work after reopen without enabling the option. GC and backup follow the actual owners, not the hints. Independent or concurrent imports may still store duplicate bytes. On Windows, a fresh apply can read a repeated physical source once under the byte budget, verify its digest and write **separate, ordinary files** with their own timestamps and attributes. No hard links, no cross-lease data cache. Entry limits do not include the working tree index; the byte budget covers cached payload bytes, not dictionary overhead. `Checkpoint.SharedFiles` counts reused payloads, not skipped hashes. `ShareSmallFiles`, `Save` and `Apply` account for verification separately when `CollectTimings` is on.

`PersistSmallFileHints = true` with positive `SharedSmallFileEntries` allows reuse after reopening, including in another process. The first eligible capture reads a disposable, checksummed `locks/small-owners.bin` (at most 16 MiB). New owners trigger an atomic rewrite; budget for this I/O, particularly for small subsequent edits. Concurrent stores can overwrite one another's hints. A miss, missing file, invalid checksum or interrupted write does not change the v2 data model. Do not back up the hints. The default is off.

### Independent packs, extent files and compact editing

```csharp
var packs = new SmallPackStore(privatePackDirectory, new SmallPackOptions { Compression = SmallPackCompression.Brotli });
var receipt = packs.Build([SmallPackInput.FromBytes("notes/a.txt", "state=ready\n"u8.ToArray())])[0];
byte[] packed = packs.Read(receipt.PackId, "notes/a.txt");
packs.Collect([receipt.PackId]);                        // keeps only the named packs

var extents = new ExtentStore(privateExtentDirectory);
extents.Put("draft-1", input);
extents.Fork("draft-1", "draft-2");                    // same immutable manifest, no copied chunks
extents.ReplaceRange("draft-2", offset, removeLength, replacement);
extents.CopyTo("draft-2", output);
extents.Collect(["draft-1", "draft-2"]);

store.Pin(basis);                                      // protect the basis from GC while editing
var compact = store.OpenCompactWorkspace("main", basis, privateEditDirectory);
var head = compact.Head();                              // Revision token plus changed entries
head = compact.WriteBatch(head.Revision, [new("notes/a.txt", "state=ready\n"u8.ToArray())]);
head = compact.Write(head.Revision, "assets/blob.bin", bigStream);
head = compact.ReplaceRange(head.Revision, "assets/blob.bin", offset, removeLength, spliceStream);
compact.CopyTo("assets/blob.bin", output);
var published = compact.Publish(head.Revision);
compact.Collect();
// Release a pin you own with store.Unpin(basis) when the draft no longer needs it.
```

- `SmallPackStore` keeps immutable packs in a private directory: each pack is a tight concatenation of slices plus a checksummed index, both read-only once published. Entries are at most `MaxEntryBytes` (64 KiB default), identical content inside one pack shares a slice (`Slices`, `DeduplicatedBytes`), and `Build` rolls to another pack at `MaxEntries`, `MaxPackBytes` or `MaxIndexBytes`. Brotli is used only when a slice strictly shrinks; empty and one-byte entries are stored uncompressed. A read reopens the pack, checks its length and recomputes the slice SHA-256 (not a whole-pack hash), so read with limits at least as large as those that built it. The caller owns which IDs are live: `Collect(liveIds)` validates every ID before deleting anything, removes dead indexes before dead data, and leaves unknown files and links alone.
- `ExtentStore` roots a logical file at its whole-file SHA-256 and length over an immutable manifest of content-defined extents, each a contiguous slice of one chunk recipe. Give `ExtentStore` its own private directory. `ChunkStore` and `ExtentStore` reject each other's roots because their collectors track different live objects. `Put` chunks the input once; `ReplaceRange` chunks only the new bytes and the chunks broken by the cut, reuses retained extents as slices and trims boundary extents at chunk boundaries; `Fork` names the same manifest under a second file ID, leaving the source version untouched. The whole-file digest is accumulated from the bytes actually read, and the composed content is streamed back and checked before a root becomes visible. `CopyTo` verifies every extent and the whole-file digest but can leave a verified prefix on error, so stage the output when that matters; `ReadRange` authenticates only the slices it touches and cannot confirm a whole-file digest. `Collect(liveFiles)` and its `keepManifests` overload validate every live manifest before deleting anything.
- `store.OpenCompactWorkspace(branch, basis, directory)` is a durable, restartable edit overlay outside the v2 store, bound to one branch and one basis generation. Small batches go to packs, streamed and spliced files to extents; the draft is a checksummed pointer file with its own `Revision` compare-and-swap token. `Publish` stages the reviewed draft into one `ChangeSet` committed against the exact basis head, so a moved branch fails instead of publishing over it; the draft stays intact after success and a repeated publish cannot advance the branch again. `Collect` removes only objects unreachable from the draft and never touches v2 payloads. `Head` reads one atomically replaced pointer without a workspace lock. `CopyTo` pins its committed objects against collection while other readers, writes and publication proceed. Mutations still serialize, and `Collect` waits for readers. Pass a cancellable token to control the lock wait during long operations. Without one, each workspace gate has a 30-second limit.
- These layers hold **file content only**: no renames, deletions, links, directories or metadata overlay, and no automatic publication, source pin, background process or hidden cleanup. Nothing in the v2 store is replaced by a pointer file. The caller retains the basis generation while editing; the edit directory must be new or empty and stays private.

### Read and copy budgets

`ReadIndexCacheEntries` (default 131,072, zero disables) limits the last validated snapshot by entries, including directories. `Manifest`, `OpenRead`, `VisitFiles` and forks of eligible full or incremental generations can reuse that immutable namespace. When creating sibling logical branches, keep the same `SnapshotStore` instance. While a sparse change set still shares the flat base, a sibling can reuse its validated index. A different index load, exceeding the budget or compacting the chain can evict it. Disk checksums are still verified for the storage chain, and mutable workspace indexes stay private. The limit is not a process memory ceiling. `MaxCopyWorkers` optionally caps concurrent Apply copy tasks **across operations on one store instance**; zero leaves each operation with its own parallelism. It does not cap hashing, synchronous deletion or other processes. See the [performance matrix](benchmarks/PerformanceMatrix/README.md) for the measured tradeoffs.

### Page indexes, delta diffs and workspace batches

```csharp
var index = store.BuildPageIndex(head);
var page = store.ReadDirectoryPage(head, "src", after: null, count: 256);
Console.WriteLine($"{index.Pages} pages, {index.SharedPages} reused; next={page.NextAfter}");
store.DropPageIndexes();

var delta = store.DiffLogicalDelta(from, to);
Console.WriteLine($"{delta.Mode}: {delta.FallbackReason}");

var plan = new WorkspaceBatchPlan().WriteText("notes/status.txt", "state=pending\n");
using var batch = store.BeginWorkspaceBatch(new WorkspaceBatchOptions
{
    SourceBranch = "main", BranchPrefix = "job", Count = 8, Directory = privateBatchDirectory,
}, plan);
var reports = await batch.RunAsync(async (item, ct) => await RunOneTask(item.Path, ct));
```

- `BuildPageIndex(generation)` writes an optional, disposable, checksummed index of a verified generation. Over a direct storage parent only the touched leaves are decoded and rewritten (`Incremental`, `SharedPages`, `RewrittenPages`); a fork identity overlay forces a full rebuild. `ReadDirectoryPage(generation, directory, after, count)` returns direct children in platform name order and takes the last returned path as the cursor. `StoreOptions.UsePageIndex` lets `Stat` and `OpenRead` consult a built index. The reader checks the manifest digests, fence order, counts, and the metadata and order of each leaf it visits. A missing, stale, older-format or structurally invalid page causes a replay from the v2 manifests. `DropPageIndexes()` removes just the cache. Keep the store private. Checksums detect damage but cannot authenticate a deliberately rewritten index with recomputed checksums.
- `DiffLogicalDelta(from, to, options)` answers a logical diff from the storage deltas of both ends up to their common storage ancestor, resolving only the names those deltas touch. Disjoint storage chains and fork identity overlays decline the fold and run the complete comparison; `Mode`, `Fallback`, `FallbackReason`, `CommonAncestor` and the fold counters record which one answered. The changes match `DiffLogical` either way, but damage confined to an entry no folded delta names is only found by the complete comparison.
- `BeginWorkspaceBatch(options, plan)` runs `Count` independent logical branches over one fixed source generation, phase by phase: `BranchAsync`, `PlanAsync`, `ForkAsync`, `EditAsync`, `CheckpointAsync`, `ReleaseAsync`, or `RunAsync` for the whole sequence. One validated `WorkspaceBatchPlan` is replayed into every branch, so N items pay for one plan. The batch creates one unique child directory below `Directory` plus the work directories, one branch per item, and an anchor branch that protects the source generation from collection until the batch is disposed. A phase owns every lease, so a concurrent phase or `Dispose` is refused rather than queued; a failing item never fails its neighbours, a cancelled round leaves untouched items at their stage, and `RunAsync` releases even after a failed or cancelled phase. `Count` is at most 1024 and `MaxParallelism` at most 64. The reported round width adapts by default. Set `AdaptiveParallelism = false` to fill every round up to the configured limit, except for the final partial round. `DeleteBranches` retires only branches still at the batch head.

### Optional workspace cleanup and reuse

`workspace.Destroy()` remains synchronous. With all writers stopped, `workspace.DestroyDeferred()` frees an owned path by renaming it into a private store directory. Check `Queued` and `Reason` for synchronous fallback or detachment. `await store.DrainReclaimsAsync()` returns outstanding errors. Reopening the store resumes queued work. `MaxPendingReclaims` and `MaxPendingReclaimBytes` limit admission by count and logical size. An attached directory stays with its owner.

For repeated **trusted** tasks on the same ReFS volume, opt in once per `SnapshotStore` instance and branch. Stop every process and close every handle before `Destroy()` or `Refork()`. Keep the pool private. This is not an isolation boundary.

```csharp
using var pool = store.EnableWorkspaceReuse("main"); // one idle tree, no speculative refill
// Optionally call await pool.WarmAsync(1) before demand. On eligible link-free ReFS trees
// this includes the initial identity walk. Rent verifies the intervening journal window.
using var first = store.Fork("main", path);         // ordinary cold fork
// Run task one; checkpoint and publish only the changes to keep.
first.Destroy();                                   // frees path and synchronously repairs or discards
using var second = store.Fork("main", anotherPath);
// Run task two. If the next task can use this same path without a gap:
using var third = second.Refork();                 // consumes second, discards unpublished edits
third.Destroy();
Console.WriteLine(pool.Snapshot());
```

- `Destroy()` still releases the caller's path. A successful return keeps a complete physical directory under `<store>.warm` (or `WarmPoolOptions.Directory`). Pool disposal unregisters the branch and removes owned idle trees; it does not revoke active workspaces. `Dispose()` on a workspace only releases its lease. Opened, attached, exact-generation and deferred forks do not participate.
- `Refork()` is an alternative to a `Destroy()` / `Fork()` pair **only** when the same path may stay present. Use the returned handle, not the old one. Interruption after repair begins may consume the old handle. An incomplete binding after process loss can be detached or discarded with `DetachIncompleteFork` / `DiscardIncompleteFork`.
- Reuse reconciles ordinary edits, additions, removals and moves directly to the observed branch head. It verifies the USN interval and file identities, reuses proven checkpoint hashes and reads replacements back. A journal gap, links, unsupported changes such as streams, excluded paths, a large branch delta or lack of room can force a synchronous discard and a cold fork. No idle proof survives process restart. Large initial forks check creation records in batches; no journal settings are changed.
- `Snapshot()` distinguishes `ColdRents`, `Adopted`, `Recycled`, `Reforked` and `RecycleMisses`. File work counters cover successful returns and same-path handoffs, not cold builds or separate idle advances. Persistent v2 identity vectors can still scale with tree size. See the [cycle benchmark](benchmarks/WorkspaceReuse/README.md) for costs including final cleanup.

The separate, manually constructed `WarmPool` still supports conservative `lease.ReturnForReuse()` with `AutoRefill = false`. Unexpected names force disposal there. A false result means the tree was discarded.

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
