using System.Diagnostics;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Own the private stage until the scan, index validation and all speculative I/O have completed.
    // A capture can pipeline an initial import OR overlap the two reads of one large edit, never both.
    private sealed class ParallelCapture(SnapshotStore store) : IDisposable
    {
        internal string? DirectoryName { get; private set; }
        internal string? PreparedPath { get; private set; }

        private Task? batch;
        private HashSet<Item>? saved;
        internal bool Prepared(Item item) => item.Path == PreparedPath || saved?.Contains(item) == true;
        internal int BackgroundWorkers => batch == null ? 0 : store.Options.CloneOptions.MaxParallelism / 2;

        // Called only for complete batches on an empty base. No callback, index or mutable list escapes
        // the scan thread. If the previous copy is busy, leave this batch for the normal sorted save.
        internal void Offer(GenerationId id, string root, List<Item> items, CancellationToken ct)
        {
            if (batch is { IsCompleted: false }) return;
            Drain();
            int offset = items.Count - HashBatchSize;
            for (int i = offset; i < items.Count; i++)
                if (items[i].Owner != id || items[i].Entry.FileId == null || items[i].Entry.Length >= SmallHashLimit) return;
            var files = new Item[HashBatchSize];
            items.CopyTo(offset, files, 0, files.Length);
            string stage = DirectoryName ?? CreateStage(id);
            // The final full index sorts the same immutable Item instances. Never skip a different item
            // with the same name or file ID (including hard links).
            (saved ??= new(ReferenceEqualityComparer.Instance)).UnionWith(files);
            int workers = store.Options.CloneOptions.MaxParallelism / 2;
            batch = Task.Run(() =>
            {
                using var meter = store.Measure(StorePhase.Save);
                store.SaveFiles(root, stage, files, workers, meter, ct);
            });
        }

        private void Drain()
        {
            var pending = batch;
            batch = null;
            pending?.GetAwaiter().GetResult();
        }

        internal void FinishImport(string root, DirectoryIndex index, Guid? rootId, UsnCursor? since, CancellationToken ct)
        {
            if (saved == null) return;
            Drain();
            ct.ThrowIfCancellationRequested();
            // A writer could have replaced an early source before the last batch was even enumerated.
            // Keep the original two-pass behavior on loss of evidence: discard and verify again in Save.
            using var meter = store.Measure(StorePhase.Save);
            if (!index.Ambiguous && rootId.HasValue && since is { } cursor)
            {
                try
                {
                    using var journal = new ChangeJournal(root);
                    bool changed = false;
                    int records = journal.Read(cursor, (c, _) =>
                    {
                        if (c.FileId == rootId || index.Names.ContainsKey(c.FileId)) changed = true;
                    }, ct);
                    if (meter != null) meter.JournalRecords = records;
                    ReFS.NoLinks(root);
                    if (!changed && Identity(root) == rootId) return;
                }
                catch (Exception e) when (ReFS.JournalUnavailable(e)) { }
            }
            if (meter != null) meter.FallbackReason = "Initial files changed or the import journal lost continuity.";
            ReFS.DeleteDirectory(Path.Combine(DirectoryName!, "files"), store.Options.CloneOptions.MaxParallelism, ct);
            saved = null;
        }

        private string CreateStage(GenerationId id)
        {
            string stage = store.Generation(id) + ".building";
            ReFS.NoLinks(Path.GetDirectoryName(stage)!);
            Native.NewDirectory(stage);
            return DirectoryName = stage;
        }

        internal bool TakeStage(string stage)
        {
            if (DirectoryName == null) return false;
            if (DirectoryName != stage) throw new InvalidDataException("Unexpected capture stage");
            DirectoryName = null; // Stage owns cleanup from this point on.
            return true;
        }

        internal string? TryPrepare(GenerationId id, PendingFile file, FileStream source, string root,
            FileMeter? scan, CancellationToken ct)
        {
            if (DirectoryName != null) throw new InvalidOperationException("Only one file can be prepared per scan.");
            var options = store.FileOptions;
            if (options.Mode == CloneMode.PhysicalCopy || file.Info.Length < options.SmallFileBytes) return null;
            var parent = Path.GetDirectoryName(store.Generation(id))!;
            ReFS.NoLinks(parent);
            uint cluster = ReFS.ClusterForTree(root, parent, options.Mode);
            if (cluster == 0) return null;
            ct.ThrowIfCancellationRequested();
            string destination = Path.Combine(CreateStage(id), "files");
            string path = ReFS.CheckedRelative(file.Path);
            ReFS.PrivateDirectory(Path.GetDirectoryName(Path.Combine(destination, path))!);
            var entry = new TreeEntry(path, EntryKind.File, file.Info.Length, file.Info.UtcTicks, file.Info.Id);
            var item = new Item(entry, id, file.Info.Attributes, file.Policy);
            string? original = null, staged = null;
            try
            {
                Parallel.Invoke(new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 },
                    () =>
                    {
                        long start = scan == null ? 0 : Stopwatch.GetTimestamp();
                        original = ReFS.HashFile(source, ct, out long bytes, HashBufferSize(entry.Length), readAhead: false);
                        scan?.Hashed(start, bytes);
                        if (bytes != entry.Length) throw new IOException("Source length changed during scan: " + path);
                    },
                    () =>
                    {
                        using var meter = store.Measure(StorePhase.Save);
                        using var copier = new ReFS.ManifestCopyWorker(cluster, options);
                        var worker = meter == null ? null : new FileMeter();
                        try { staged = CopyAndHash(root, destination, item, copier, worker, ct, readAhead: false); }
                        finally { meter?.AddWorker(worker!); }
                    });
            }
            catch (AggregateException error) when (error.InnerExceptions.Count == 1)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error.InnerExceptions[0]);
            }
            ct.ThrowIfCancellationRequested();
            if (original == null || staged != original) throw new IOException("File changed during checkpoint: " + path);
            if (original == file.Prior?.Entry.Sha256 || original == file.Old?.Entry.Sha256)
                ReFS.DeleteDirectory(destination); // Keep the previous immutable owner.
            else PreparedPath = path;
            return original;
        }

        public void Dispose()
        {
            // Only a failed scan exits before FinishImport. Drain before deletion, preserving its original error.
            if (batch != null) try { Drain(); } catch { }
            if (DirectoryName != null && Directory.Exists(DirectoryName)) ReFS.DeleteDirectory(DirectoryName);
        }
    }
}
