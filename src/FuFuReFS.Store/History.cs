using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // The open lock serializes initializers. The exclusive store lock drains readers before any upgrade.
    // A crash leaves a recognizable marker and a mix of complete v1 and v2 manifests, never a partial one.
    private void Upgrade(string marker, string format)
    {
        using var guard = Enter(exclusive: true);
        var ids = Directory.EnumerateDirectories(Path.Combine(Root, "generations"))
            .Select(Path.GetFileName).Where(s => Guid.TryParseExact(s, "N", out _))
            // v1 backups can contain just the files area for an owner that predates a compacted head.
            .Select(s => new GenerationId(s!)).Where(id => File.Exists(ManifestPath(id))).ToArray();
        foreach (var id in ids) _ = ReadManifest(id, true, out _);
        Write(marker, format + "/migrating");
        foreach (var id in ids)
        {
            var r = ReadManifest(id, true, out bool legacy);
            if (legacy) WriteManifest(ManifestPath(id), r);
        }
        Write(marker, format);
    }

    private static byte[] WriteManifest(string path, Revision revision)
    {
        byte[] digest;
        var temp = path + ".pending";
        if (File.Exists(temp)) ReFS.DeleteSingleEntry(temp, false);
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                output.Write(Magic);
                output.Position = 38;
                using (var compressed = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
                    JsonSerializer.Serialize(compressed, revision);
                output.Position = 38;
                digest = SHA256.HashData(output);
                output.Position = 6;
                output.Write(digest);
                output.Flush(true);
            }
            File.SetAttributes(temp, File.GetAttributes(temp) | FileAttributes.ReadOnly);
            if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            File.Move(temp, path, true);
            return digest;
        }
        finally
        {
            if (File.Exists(temp)) ReFS.DeleteSingleEntry(temp, false);
            if (File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
    }

    private void EnsureAvailable(GenerationId id)
    {
        if (File.Exists(ExpiredPath(id))) throw new InvalidOperationException($"Generation {id} has only metadata. Its data was reclaimed.");
    }

    internal DirectoryIndex LoadAvailable(GenerationId id) => LoadIndex(id, requireAvailable: true, out _);

    /// <summary>Reads ancestry and availability even when only the manifest is retained.</summary>
    public RevisionInfo GetRevision(GenerationId id)
    {
        using var access = Enter();
        return Info(ReadRevision(id));
    }

    private RevisionInfo Info(Revision r) => new(r.Id, r.StorageParent, r.Depth, Array.AsReadOnly(r.LogicalParents),
        r.CreatedUtc, r.HistoryTruncated, File.Exists(ExpiredPath(r.Id))) { Commit = r.Commit };

    /// <summary>Returns the unique best common ancestor. Incomplete, unrelated or ambiguous histories fail closed.</summary>
    public GenerationId FindMergeBase(GenerationId ours, GenerationId theirs, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        return MergeBase(ours, theirs, ct);
    }

    private GenerationId MergeBase(GenerationId ours, GenerationId theirs, CancellationToken ct)
    {
        var nodes = new Dictionary<GenerationId, RevisionInfo>();
        HashSet<GenerationId> Ancestors(GenerationId tip)
        {
            var found = new HashSet<GenerationId>();
            var todo = new Stack<GenerationId>();
            todo.Push(tip);
            while (todo.TryPop(out var id))
            {
                ct.ThrowIfCancellationRequested();
                if (!found.Add(id)) continue;
                if (!nodes.TryGetValue(id, out var info)) nodes.Add(id, info = Info(ReadRevision(id)));
                foreach (var parent in info.LogicalParents) todo.Push(parent);
            }
            return found;
        }
        var left = Ancestors(ours);
        var right = Ancestors(theirs);
        // A known ancestor is sufficient even if the history behind that ancestor has been cut.
        if (left.Contains(theirs)) return theirs;
        if (right.Contains(ours)) return ours;
        left.IntersectWith(right);
        if (nodes.Values.Any(n => n.HistoryTruncated && !left.Contains(n.Id)))
            throw new InvalidOperationException("Merge base is unknown because history was truncated.");
        // Every parent of a common node is itself common. Discard only those dominated candidates.
        var best = new HashSet<GenerationId>(left);
        foreach (var common in left) best.ExceptWith(nodes[common].LogicalParents);
        return best.Count switch
        {
            1 => best.First(),
            0 => throw new InvalidOperationException("No common ancestor in the version graph."),
            _ => throw new InvalidOperationException("Multiple best merge bases. Select an explicit baseline.")
        };
    }
}
