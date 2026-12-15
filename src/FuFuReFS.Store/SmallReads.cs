using System.Diagnostics;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    private readonly record struct OwnerKey(GenerationId Id, string Name);
    private sealed record SmallRead(string Digest, Lazy<byte[]> Bytes);

    // One Apply only. No persistent trust in payload bytes and no need for journal continuity.
    // Index only paths that actually name another owner path, not every small file in the tree.
    private Dictionary<OwnerKey, SmallRead>? PlanSmallReads(Item[] copies, uint cluster, PhaseMeter? meter, CancellationToken ct)
    {
        long budget = Options.SharedSmallFileReadBytes;
        if (!OperatingSystem.IsWindows() || Options.SharedSmallFileEntries == 0 || budget == 0) return null;
        // A different path in a previous generation does not imply a second consumer in this fork.
        // Only reserve memory, hash and create a lazy reader on the second actual use of the same owner.
        Dictionary<OwnerKey, bool>? candidates = null;
        foreach (var item in copies)
        {
            if (item.OwnerPath == null || item.Entry.Length is < 0 or >= SmallOwnerLimit ||
                cluster != 0 && item.Entry.Length >= cluster || item.Entry.Length > budget) continue;
            (candidates ??= []).TryAdd(new(item.Owner!.Value, item.SourcePath), false);
            if (candidates.Count == Options.SharedSmallFileEntries) break;
        }
        if (candidates == null) return null;
        Dictionary<OwnerKey, SmallRead>? plan = null;
        foreach (var item in copies)
        {
            ct.ThrowIfCancellationRequested();
            var key = new OwnerKey(item.Owner!.Value, item.SourcePath);
            if (!candidates.TryGetValue(key, out bool seen)) continue;
            if (!seen) { candidates[key] = true; continue; }
            candidates.Remove(key);
            if (item.Entry.Length is < 0 or >= SmallOwnerLimit || item.Entry.Length > budget ||
                cluster != 0 && item.Entry.Length >= cluster) continue;
            plan ??= [];
            plan.Add(key, new(item.Entry.Sha256!, new(() =>
            {
                ct.ThrowIfCancellationRequested();
                long start = meter == null ? 0 : Stopwatch.GetTimestamp();
                using var input = Native.OpenStoreFile(Native.LongPath(Source(item)), false, out var flags);
                if (!flags.HasFlag(FileAttributes.ReadOnly) || Native.TryFileIdentity(input) is not Guid id || id == Guid.Empty ||
                    Native.GetFileSize(input) != item.Entry.Length) throw new InvalidDataException("Invalid shared source: " + item.SourcePath);
                var bytes = new byte[(int)item.Entry.Length];
                for (int at = 0; at < bytes.Length;)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = RandomAccess.Read(input, bytes.AsSpan(at), at);
                    if (count == 0) throw new EndOfStreamException(item.SourcePath);
                    at += count;
                }
                if (Convert.ToHexString(SHA256.HashData(bytes)) != item.Entry.Sha256)
                    throw new InvalidDataException("Corrupt shared source: " + item.SourcePath);
                if (meter != null) lock (meter) meter.Hashed(start, bytes.Length);
                return bytes;
            })));
            budget -= item.Entry.Length;
            if (plan.Count == Options.SharedSmallFileEntries || budget == 0) break;
        }
        return plan;
    }

    private static CloneReport WriteShared(string file, Item item, SmallRead read, ReFS.ManifestCopyWorker worker,
        bool track, CancellationToken ct)
    {
        var bytes = read.Bytes.Value;
        if (read.Digest != item.Entry.Sha256 || bytes.Length != item.Entry.Length)
            throw new InvalidDataException("Conflicting small source: " + item.SourcePath);
        ct.ThrowIfCancellationRequested();
        var path = Native.LongPath(file);
        var output = Native.OpenStoreFile(path, create: true);
        try
        {
            using (output)
            {
                if (track)
                {
                    worker.SourceReadOnly = true;
                    worker.DestinationId = Native.TryFileIdentity(output);
                }
                Native.WriteSequential(output, bytes, bytes.Length);
                Native.SetLastWriteTime(output, new DateTime(item.Entry.LastWriteUtcTicks, DateTimeKind.Utc).ToFileTimeUtc(),
                    item.Attributes & PortableFlags);
            }
        }
        catch
        {
            try { Native.DeleteEntryWindows(path, isDirectory: false); } catch { }
            throw;
        }
        return new(1, 0, 0, 0, bytes.Length, 0);
    }
}
