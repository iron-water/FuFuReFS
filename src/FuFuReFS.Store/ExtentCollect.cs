namespace FuFuReFS.Store;

public sealed partial class ExtentStore
{
    /// <summary>Reclaims every object unreachable from the given live file identifiers: dead roots, unreachable
    /// manifests, unreferenced recipes and chunks outside any live extent slice. Live files are untouched. A live
    /// identifier without a root keeps nothing and is not an error. Every live manifest is validated before
    /// anything is deleted, so a damaged or missing object aborts the sweep without removing data.</summary>
    public ExtentCollection Collect(IEnumerable<string> liveFiles, CancellationToken ct = default) =>
        Collect(liveFiles, [], ct);

    /// <summary>Reclaims unreachable objects while retaining the listed content-addressed manifests as extra
    /// roots, for callers that still hold the roots of earlier versions. Every live file and every retained
    /// manifest is validated before anything is deleted.</summary>
    public ExtentCollection Collect(IEnumerable<string> liveFiles, IEnumerable<string> keepManifests, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(liveFiles);
        ArgumentNullException.ThrowIfNull(keepManifests);
        using var gate = chunks.Gate(ct);
        var liveRoots = new HashSet<string>(StringComparer.Ordinal);
        var liveManifests = new HashSet<string>(StringComparer.Ordinal);
        foreach (string fileId in liveFiles)
        {
            ct.ThrowIfCancellationRequested();
            ValidateId(fileId);
            string key = RootKey(fileId);
            string path = Path.Combine(FilesArea, key);
            if (!File.Exists(path)) continue;
            var binding = SnapshotStore.Read<ExtentBinding>(path);
            if (binding.FileId != fileId || !ReFS.IsDigest(binding.ManifestId))
                throw new InvalidDataException("Invalid extent file root.");
            liveRoots.Add(key);
            liveManifests.Add(binding.ManifestId);
        }
        foreach (string manifestId in keepManifests)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReFS.IsDigest(manifestId)) throw new InvalidDataException("Invalid manifest name.");
            liveManifests.Add(manifestId);
        }
        // Exact liveness: a slice keeps only the chunks it covers, so chunks trimmed out of a recipe that is still
        // referenced by another slice are reclaimed as soon as no live slice covers them.
        var liveRecipes = new HashSet<string>(StringComparer.Ordinal);
        var liveChunks = new HashSet<string>(StringComparer.Ordinal);
        var recipes = new RecipeCache(chunks, ct);
        foreach (string manifestId in liveManifests)
        {
            var manifest = LoadManifest(manifestId, ct);
            foreach (var span in manifest.Spans)
            {
                ct.ThrowIfCancellationRequested();
                liveRecipes.Add(span.Recipe);
                foreach (var record in recipes.Slice(span)) liveChunks.Add(record.Digest);
            }
        }
        int removedFiles = SweepRoots(liveRoots, ct);
        int removedManifests = SweepManifests(liveManifests, ct);
        var swept = chunks.SweepLocked(liveRecipes, liveChunks, ct);
        return new ExtentCollection(removedFiles, removedManifests, swept.RemovedRecipes, swept.RemovedChunks, swept.RemovedChunkBytes)
        {
            KeptFiles = liveRoots.Count,
            KeptManifests = liveManifests.Count,
            KeptChunks = liveChunks.Count
        };
    }

    // Drops bindings of files that are no longer live and staging files of interrupted publications.
    private int SweepRoots(HashSet<string> live, CancellationToken ct)
    {
        int removed = 0;
        ReFS.NoLinks(FilesArea);
        foreach (string path in Directory.EnumerateFiles(FilesArea))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (ReFS.IsDigest(name))
            {
                if (live.Contains(name)) continue;
                ReFS.NoLinks(path);
                File.Delete(path);
                removed++;
            }
            else if (name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.Ordinal)) DeleteDropped(path);
        }
        return removed;
    }

    // Drops unreachable manifest objects and staging files of interrupted publications.
    private int SweepManifests(HashSet<string> live, CancellationToken ct)
    {
        int removed = 0;
        ReFS.NoLinks(ExtentsArea);
        foreach (string shard in Directory.EnumerateDirectories(ExtentsArea))
        {
            ct.ThrowIfCancellationRequested();
            ReFS.NoLinks(shard);
            string prefix = Path.GetFileName(shard);
            if (prefix.Length != 2) continue;
            foreach (string path in Directory.EnumerateFiles(shard))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (!ReFS.IsDigest(name) || !name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.Ordinal)) DeleteDropped(path);
                    continue;
                }
                if (live.Contains(name)) continue;
                ReFS.NoLinks(path);
                File.Delete(path);
                removed++;
            }
        }
        return removed;
    }

    private static void DeleteDropped(string path)
    {
        ReFS.NoLinks(path);
        File.Delete(path);
    }
}
