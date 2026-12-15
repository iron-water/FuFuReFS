using System.Diagnostics;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // At most one payload per capture. The source handle stays open without write sharing
    // until the independent hash of the actual private copy has also completed.
    private sealed class ParallelCapture(SnapshotStore store) : IDisposable
    {
        internal string? DirectoryName { get; private set; }
        internal string? PreparedPath { get; private set; }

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
            string stage = store.Generation(id) + ".building";
            var parent = Path.GetDirectoryName(stage)!;
            ReFS.NoLinks(parent);
            uint cluster = ReFS.ClusterForTree(root, parent, options.Mode);
            if (cluster == 0) return null;
            ct.ThrowIfCancellationRequested();
            Native.NewDirectory(stage);
            DirectoryName = stage;
            string destination = Path.Combine(stage, "files");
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
                        original = ReFS.HashFile(source, ct, out long bytes, HashBufferSize(entry.Length));
                        scan?.Hashed(start, bytes);
                        if (bytes != entry.Length) throw new IOException("Source length changed during scan: " + path);
                    },
                    () =>
                    {
                        using var meter = store.Measure(StorePhase.Save);
                        using var copier = new ReFS.ManifestCopyWorker(cluster, options);
                        var worker = meter == null ? null : new FileMeter();
                        try { staged = CopyAndHash(root, destination, item, copier, worker, ct); }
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
            if (DirectoryName != null && Directory.Exists(DirectoryName)) ReFS.DeleteDirectory(DirectoryName);
        }
    }
}
