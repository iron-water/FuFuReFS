namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private sealed class PageIndexFallbackException : Exception;

    // One private name table, sharing immutable records with the verified baseline (or lazily backed by a
    // verified PageRoot when committing sparse edits against an uncached generation). Only final payloads
    // are staged. A copy followed by an edit to either name cannot change the other's recipe.
    private sealed class ChangePlan
    {
        private readonly SnapshotStore store;
        private readonly ReadState? basis;
        private readonly PageRoot? pagedRoot;
        private readonly GenerationId id;
        private readonly CancellationToken ct;
        private readonly SnapshotItems? items;
        private readonly Dictionary<string, Item?>? sparseOverlay;
        private readonly Dictionary<int, Item[]>? leafCache;
        private readonly Dictionary<string, FileRecipe> recipes = new(ReFS.PathComparer);
        private readonly HashSet<string> touched = new(ReFS.PathComparer);
        private long files;
        private Int128 bytes;

        internal ChangePlan(SnapshotStore store, ReadState basis, GenerationId id, CancellationToken ct)
        {
            (this.store, this.basis, this.id, this.ct) = (store, basis, id, ct);
            items = new(basis.Items);
            files = basis.FileCount;
            bytes = basis.Bytes;
        }

        internal ChangePlan(SnapshotStore store, PageRoot root, GenerationId id, CancellationToken ct)
        {
            (this.store, pagedRoot, this.id, this.ct) = (store, root, id, ct);
            sparseOverlay = new(ReFS.PathComparer);
            leafCache = [];
            files = root.FileCount!.Value;
            bytes = root.LogicalBytes!.Value;
        }

        private Item? GetBaseline(string path)
        {
            if (basis != null) return basis.Items.Get(path);
            try
            {
                if (store.TryReadOneFromRoot(pagedRoot!, path, out var found, leafCache)) return found;
            }
            catch (Exception e) when (PageMiss(e)) { }
            throw new PageIndexFallbackException();
        }

        private Item? GetCurrent(string path) =>
            items != null ? items.Get(path)
            : sparseOverlay!.TryGetValue(path, out var value) ? value : GetBaseline(path);

        private void SetCurrent(string path, Item? value)
        {
            if (items != null) { items.Set(path, value); return; }
            sparseOverlay![path] = value;
        }

        private Item? Check(string path)
        {
            ct.ThrowIfCancellationRequested();
            var item = GetCurrent(path);
            if (store.PolicyOf(path) != EntryPolicy.Track || item is { Policy: not EntryPolicy.Track } ||
                item?.Entry.SnapshotOnly == true) throw new IOException("Not a tracked path: " + path);
            if (item != null && (item.Path != path || item.Entry.Kind is not (EntryKind.Directory or EntryKind.File)))
                throw new IOException("Use the exact stored name of a regular file or directory: " + path);
            return item;
        }

        private string Name(string raw)
        {
            string path = ChangePath(raw);
            string parent = Path.GetDirectoryName(path)!;
            if (parent.Length != 0 && Check(parent)?.Entry.Kind != EntryKind.Directory)
                throw new DirectoryNotFoundException(parent);
            return path;
        }

        private void Set(string path, Item? item, FileRecipe? recipe = null)
        {
            if (GetCurrent(path) is { Entry.Kind: EntryKind.File } old)
            {
                files--;
                bytes -= old.Entry.Length;
            }
            recipes.Remove(path);
            touched.Add(path);
            SetCurrent(path, item);
            if (item?.Entry.Kind != EntryKind.File) return;
            files++;
            bytes += item.Entry.Length;
            if (recipe != null) recipes.Add(path, recipe);
        }

        internal bool Prepare(List<ChangeSet.Operation> operations)
        {
            foreach (var op in operations)
            {
                ct.ThrowIfCancellationRequested();
                if (op.Kind == ChangeSet.Kind.Require) continue; // dependency belongs to the immutable baseline
                string path = Name(op.Path);
                var item = Check(path);
                switch (op.Kind)
                {
                    case ChangeSet.Kind.CreateDirectory:
                        if (item != null) throw new IOException("Destination exists: " + path);
                        Set(path, new(new(path, EntryKind.Directory), null, FileAttributes.Directory, EntryPolicy.Track) { LogicalId = Guid.NewGuid() });
                        break;
                    case ChangeSet.Kind.Write:
                    case ChangeSet.Kind.ReplaceRange:
                    case ChangeSet.Kind.Append:
                    case ChangeSet.Kind.EditAll:
                    case ChangeSet.Kind.ReplaceLines:
                    case ChangeSet.Kind.EditText:
                        Write(op, path, item);
                        break;
                    default:
                        ChangeNames(op, item ?? throw new FileNotFoundException(path));
                        break;
                }
            }
            if (files > store.Options.MaxFiles || bytes > store.Options.MaxLogicalBytes)
                throw new NotSupportedException($"Change set exceeds configured limits ({files} files, {bytes} bytes).");
            touched.RemoveWhere(path =>
            {
                var current = GetCurrent(path);
                var previous = GetBaseline(path);
                if (current == previous) return true;
                // Returning an unmodified name to its origin also restores the original identity.
                if (current == null || previous == null || current.Owner != previous.Owner ||
                    current.Identity != previous.Identity || current.SourcePath != previous.SourcePath || !current.Same(previous)) return false;
                SetCurrent(path, previous);
                return true;
            });
            return touched.Count != 0;
        }

        private void Write(ChangeSet.Operation op, string path, Item? old)
        {
            if (old?.Entry.Kind == EntryKind.Directory) throw new IOException("Cannot write a directory: " + path);
            if (op.Restore is { } restored)
            {
                if (restored.Path != path || restored.Policy != EntryPolicy.Track || restored.Entry.Kind != EntryKind.File ||
                    restored.Entry.SnapshotOnly || restored.Owner == null) throw new IOException("Invalid restore source: " + path);
                // SavePayloads verifies a reused owner under the same GC guard as the final CAS. A no-op
                // still has to verify the existing bytes: it has no SavePayloads phase of its own.
                if (restored.Same(old))
                {
                    store.VerifyOwner(old!, null, ct);
                    return;
                }
                Set(path, restored with { Entry = restored.Entry with { FileId = null }, LogicalId = old?.Identity ?? Guid.NewGuid() });
                return;
            }
            Piece content = new(0, op.Input?.Length ?? op.Bytes!.LongLength, op.Bytes, op.Input);
            FileRecipe recipe;
            long length;
            if (op.Kind == ChangeSet.Kind.Write)
            {
                length = content.Length;
                string? digest = op.Input?.Digest;
                if (old != null && old.Owner != id && old.Entry.Length == length)
                {
                    digest ??= Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(op.Bytes!));
                    if (old.Entry.Sha256 == digest)
                    {
                        // Equal caller bytes alone cannot vouch for a reused payload on disk.
                        using var meter = store.Measure(StorePhase.Save);
                        store.VerifyOwner(old, meter, ct);
                        return;
                    }
                }
                recipe = FileRecipe.Create(content, digest);
            }
            else
            {
                if (old == null) throw new FileNotFoundException(path);
                long size = old.Entry.Length;
                var before = recipes.GetValueOrDefault(path) ?? FileRecipe.FromOwner(old);
                if (op.Kind == ChangeSet.Kind.Append) op = op with { Offset = size };
                if (op.Kind is ChangeSet.Kind.EditText or ChangeSet.Kind.EditAll or ChangeSet.Kind.ReplaceLines)
                {
                    if (size > op.MaxBytes) throw new NotSupportedException("Text edit exceeds maxBytes: " + path);
                    op = store.TextSplice(before, (int)size, op, ct);
                    content = new(0, op.Bytes!.LongLength, op.Bytes);
                }
                if (op.Offset < 0 || op.Offset > size || op.RemoveLength < 0 || op.RemoveLength > size - op.Offset)
                    throw new ArgumentOutOfRangeException(nameof(op), "Range outside file: " + path);
                if (op.RemoveLength == 0 && content.Length == 0) return;
                length = checked(size - op.RemoveLength + content.Length);
                recipe = before.Splice(op.Offset, op.RemoveLength, content, ct);
            }
            var mode = old?.Entry.Mode ?? (OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var entry = new TreeEntry(path, EntryKind.File, length, DateTime.UtcNow.Ticks, Mode: mode);
            var attributes = old == null ? (OperatingSystem.IsWindows() ? FileAttributes.Archive : FileAttributes.Normal)
                : old.Attributes & PortableFlags;
            Set(path, new(entry, id, attributes, EntryPolicy.Track) { LogicalId = old?.Identity ?? Guid.NewGuid() }, recipe);
        }

        private void ChangeNames(ChangeSet.Operation op, Item root)
        {
            string prefix = root.Path + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string? dest = op.Kind == ChangeSet.Kind.Delete ? null : Name(op.Target!);
            if (dest != null)
            {
                var existing = Check(dest);
                if (dest.StartsWith(prefix, comparison) || ReFS.PathComparer.Equals(dest, root.Path))
                    throw new IOException("Destination is the source or inside it: " + dest);
                if (existing != null)
                {
                    if (!op.Overwrite || root.Entry.Kind != EntryKind.File || existing.Entry.Kind != EntryKind.File)
                        throw new IOException("Destination exists: " + dest);
                    Set(dest, null);
                }
            }

            // Snapshot the subtree before touching the table. A directory cannot silently carry links
            // or excluded/snapshot-only descendants into another policy domain.
            var subtree = new List<Item> { root };
            if (root.Entry.Kind == EntryKind.Directory)
            {
                if (items == null) throw new PageIndexFallbackException();
                foreach (var child in items.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!child.Path.StartsWith(prefix, comparison)) continue;
                    if (dest == null && !op.Recursive) throw new IOException("Directory not empty: " + root.Path);
                    subtree.Add(Check(child.Path)!);
                }
            }
            foreach (var item in subtree)
            {
                ct.ThrowIfCancellationRequested();
                if (dest != null)
                {
                    string path = dest + item.Path[root.Path.Length..];
                    if (Check(path) != null) throw new IOException("Destination exists: " + path);
                    var copy = item with { Entry = item.Entry with { RelativePath = path, FileId = null },
                        LogicalId = op.Kind == ChangeSet.Kind.Copy ? Guid.NewGuid() : item.Identity,
                        OwnerPath = item.Owner == null || item.Owner == id || item.SourcePath == path ? null : item.SourcePath };
                    Set(path, copy, recipes.GetValueOrDefault(item.Path));
                }
                if (op.Kind != ChangeSet.Kind.Copy) Set(item.Path, null);
            }
        }

        // Resolve all aliases first. Only independent final payloads run in parallel. Workers never
        // mutate the name table or run a user callback, and drain before Stage can publish or clean up.
        private void SavePayloads(string stage)
        {
            using var meter = store.Measure(StorePhase.Save);
            var owners = new Dictionary<FileRecipe, int>();
            var verified = new HashSet<(GenerationId, string, string?, long)>();
            var jobs = new List<(Item Item, FileRecipe? Recipe)>();
            var parents = new HashSet<string>(ReFS.PathComparer);
            foreach (var path in touched)
            {
                ct.ThrowIfCancellationRequested();
                if (GetCurrent(path) is not { } item) continue;
                ValidateItem(item);
                if (recipes.TryGetValue(path, out var recipe))
                {
                    if (!owners.TryAdd(recipe, jobs.Count)) continue;
                    string parent = Path.GetDirectoryName(item.Path)!;
                    if (parents.Add(parent)) ReFS.PrivateDirectory(Path.Combine(stage, "files", parent));
                    jobs.Add((item, recipe));
                }
                else if (item.Owner is { } source && verified.Add((source, item.SourcePath, item.Entry.Sha256, item.Entry.Length)))
                    jobs.Add((item, null));
            }
            var results = new Item[jobs.Count];
            void Save(int i, FileMeter? worker)
            {
                ct.ThrowIfCancellationRequested();
                var (item, recipe) = jobs[i];
                if (recipe == null) store.VerifyOwner(item, worker, ct);
                else results[i] = store.WriteRecipe(stage, item, recipe, worker, ct);
            }
            int workers = store.Options.CloneOptions.MaxParallelism;
            if (jobs.Count < 2 || workers == 1)
            {
                var worker = meter == null ? null : new FileMeter();
                try { for (int i = 0; i < jobs.Count; i++) Save(i, worker); }
                finally { meter?.AddWorker(worker!); }
            }
            else
            {
                try
                {
                    Parallel.For(0, jobs.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = workers },
                        () => meter == null ? null : new FileMeter(),
                        (i, _, worker) => { Save(i, worker); return worker; }, worker => meter?.AddWorker(worker!));
                }
                catch (AggregateException error) when (error.InnerExceptions.Count == 1)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
                }
            }
            if (store.Options.ShareWholeFiles && owners.Count != 0)
            {
                var positions = owners.Values.ToArray();
                var payloads = positions.Select(i => results[i]).ToList();
                store.ShareSmallFiles(Path.Combine(stage, "files"), id, payloads, ct, staged: true);
                for (int i = 0; i < positions.Length; i++) results[positions[i]] = payloads[i];
            }
            foreach (var (path, recipe) in recipes)
            {
                ct.ThrowIfCancellationRequested();
                var owner = results[owners[recipe]];
                var item = GetCurrent(path)!;
                SetCurrent(item.Path, item.Path == owner.Path ? owner : item with
                {
                    Entry = item.Entry with { Sha256 = owner.Entry.Sha256 }, Owner = owner.Owner,
                    OwnerPath = item.Path == owner.SourcePath ? null : owner.SourcePath
                });
            }
        }

        internal Revision Build(string stage, GenerationId parent)
        {
            SavePayloads(stage);
            int basisDepth = basis?.Depth ?? pagedRoot!.Depth!.Value;
            bool compact = basisDepth >= store.Options.CompactEvery - 1;
            IEnumerable<Item> updates = compact ? items!.Values : touched.Select(GetCurrent).OfType<Item>();
            return new(id, compact ? null : parent, compact ? 0 : basisDepth + 1, null, null,
                store.Options.PolicyVersion, updates.OrderBy(i => i.Path, StringComparer.Ordinal).ToArray(),
                compact ? [] : touched.Where(p => GetCurrent(p) == null).Order(StringComparer.Ordinal).ToArray(),
                [parent], DateTime.UtcNow);
        }

        // Keep only the immutable result, never the edit buffers, the plan or its predecessor. The
        // private table was derived by validated operations; build the sorted tree only for a tree reader.
        internal ReadView? Snapshot(Revision tip, byte[] digest)
        {
            if (basis == null || items == null) return null;
            int limit = store.Options.ReadIndexCacheEntries;
            if (limit == 0 || items.Count > limit || tip.Depth >= limit || tip.Depth != 0 && basis.Proof == null) return null;
            ManifestStamp[] proof = tip.Depth == 0 ? [new(id, digest)] : [new(id, digest), .. basis.Proof!];
            var table = items.ForCache(limit, tip);
            var tree = new Lazy<TreeManifest>(() => new(table.Values.Select(x => x.Entry).ToArray(), true, deferTreeHash: true));
            return new(proof, CacheableTip(tip, limit), new(table, tree, files, (long)bytes,
                tip.Depth, tip.PolicyVersion, proof, tip.LogicalParents, basis.SharedOrigin(table)));
        }
    }

    private bool HasCachedSnapshot(GenerationId id)
    {
        var view = readView;
        if (view?.State is not { } tip) return false;
        return view.Chain[0].Id == id || tip.Origin?.Proof is { } p && p[0].Id == id;
    }

    private bool TryCommitSparse(string branch, GenerationId expected, List<ChangeSet.Operation> operations,
        CancellationToken ct, CommitMetadata? metadata, out PublishResult result)
    {
        result = default!;
        if (!Options.UsePageIndex || HasCachedSnapshot(expected)) return false;
        PageRoot? root;
        try { root = TryRoot(expected, ct); }
        catch (Exception e) when (PageMiss(e)) { return false; }
        if (root is not { FileCount: not null, LogicalBytes: not null, Depth: { } depth, PolicyVersion: { } policy } ||
            depth >= Options.CompactEvery - 1)
            return false;
        if (policy != Options.PolicyVersion) throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        var id = GenerationId.New();
        var plan = new ChangePlan(this, root, id, ct);
        bool changed;
        try { changed = plan.Prepare(operations); }
        catch (PageIndexFallbackException) { return false; }
        if (changed)
        {
            Revision? tip = null;
            _ = Stage(id, stage =>
            {
                var built = plan.Build(stage, expected);
                tip = metadata == null ? built : built with { Commit = metadata };
                return tip;
            }, ct);
            if (Options.ShareWholeFiles) RememberSmallFiles(id, [.. tip!.Updates], ct);
        }
        using var guard = LockBranch(branch, ct);
        var observed = Head(branch);
        if (observed != expected)
        {
            result = new(false, observed);
            return true;
        }
        ct.ThrowIfCancellationRequested();
        if (!changed)
        {
            result = new(true, expected);
            return true;
        }
        Write(HeadPath(branch), new Pointer(branch, id));
        result = new(true, id);
        return true;
    }

    internal PublishResult CommitChanges(string branch, GenerationId expected, List<ChangeSet.Operation> operations,
        CancellationToken ct, bool guarded = false, CommitMetadata? metadata = null)
    {
        using var access = Enter(ct);
        var observed = Head(branch);
        if (!guarded && observed != expected) return new(false, observed);
        EnsureAvailable(expected);
        if (observed == expected && TryCommitSparse(branch, expected, operations, ct, metadata, out var sparse))
        {
            if (sparse.Published || !guarded) return sparse;
            observed = sparse.Head;
        }
        var original = ReadSnapshot(expected, ct);
        for (int retry = 0; ; retry++)
        {
            var basis = original;
            if (observed != expected)
            {
                EnsureAvailable(observed);
                basis = ReadSnapshot(observed, ct);
                if (!PathsUnchanged(original, basis, operations, ct)) return new(false, observed);
            }
            var result = CommitAgainst(branch, observed, basis, operations, ct, metadata);
            if (result.Published || !guarded || retry == 3) return result;
            observed = result.Head; // Always compare with the original expectation, not the preceding attempt.
        }
    }

    private PublishResult CommitAgainst(string branch, GenerationId expected, ReadState basis,
        List<ChangeSet.Operation> operations, CancellationToken ct, CommitMetadata? metadata = null)
    {
        if (basis.PolicyVersion != Options.PolicyVersion) throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        var id = GenerationId.New();
        var plan = new ChangePlan(this, basis, id, ct);
        ReadView? next = null;
        bool changed = plan.Prepare(operations);
        if (changed)
        {
            Revision? tip = null;
            // Build itself is untouched: the metadata rides on the revision handed to the manifest writer,
            // and tip carries it too so the cached read view matches the manifest on disk.
            var digest = Stage(id, stage =>
            {
                var built = plan.Build(stage, expected);
                tip = metadata == null ? built : built with { Commit = metadata };
                return tip;
            }, ct);
            if (Options.ShareWholeFiles) RememberSmallFiles(id, [.. tip!.Updates], ct);
            next = plan.Snapshot(tip!, digest!);
        }

        // As in Publish, an interrupted or losing candidate is unreachable and eligible for normal GC.
        using var guard = LockBranch(branch, ct);
        var observed = Head(branch);
        if (observed != expected) return new(false, observed);
        ct.ThrowIfCancellationRequested();
        if (!changed) return new(true, expected);
        Write(HeadPath(branch), new Pointer(branch, id));
        if (next != null) readView = next;
        return new(true, id);
    }
}
