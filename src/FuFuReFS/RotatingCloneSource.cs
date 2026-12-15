using System.Text.Json;

namespace FuFuReFS;

public sealed record RotationReport(CloneReport CloneResult, bool Rotated, long RotationBytes);

/// <summary>One immutable file and a private state directory. Counts are a conservative scheduling hint, not extent refcounts.</summary>
public sealed class RotatingCloneSource
{
    private readonly string source, directory;
    private readonly int threshold;
    private sealed record State(string Source, long Length, long Timestamp, Guid? Id, int Uses);

    public RotatingCloneSource(string source, string stateDirectory, int rotateAfter = 8000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rotateAfter);
        this.source = Path.GetFullPath(source);
        ReFS.NoLinks(this.source);
        if (!File.Exists(this.source)) throw new FileNotFoundException("Expected an immutable regular file.", source);
        directory = ReFS.PrivateDirectory(stateDirectory);
        if (ReFS.Within(this.source, directory)) throw new ArgumentException("Keep the clone source outside the private state directory.");
        threshold = rotateAfter;
    }

    public RotationReport CloneTo(string destination, CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        string target = Path.GetFullPath(destination);
        if (ReFS.Within(target, directory)) throw new ArgumentException("Destination is inside the rotation directory.", nameof(destination));
        using var guard = AtomicFiles.Lock(Path.Combine(directory, "rotation.lock"), cancellationToken);
        string metadata = Path.Combine(directory, "rotation.json"), replica = Path.Combine(directory, "replica");
        ReFS.NoLinks(source);
        var info = new FileInfo(source);
        var state = new State(source, info.Length, info.LastWriteTimeUtc.Ticks,
            OperatingSystem.IsWindows() ? Native.FileIdentity(source) : null, 0);
        int uses = 0;
        if (File.Exists(metadata))
        {
            ReFS.NoLinks(metadata);
            using var stream = File.OpenRead(metadata);
            var saved = JsonSerializer.Deserialize<State>(stream) ?? throw new InvalidDataException("Invalid rotation state.");
            if (saved.Uses < 0 || saved with { Uses = 0 } != state)
                throw new InvalidDataException("The baseline changed. Use a new rotation directory.");
            uses = saved.Uses;
        }
        else if (File.Exists(replica) || File.Exists(replica + ".pending"))
            throw new InvalidDataException("Unowned replica in rotation directory.");

        // Persist the reservation before creating the destination. A crash can overcount, never publish partial data.
        var chosen = Select(source, replica, uses, threshold, cancellationToken);
        AtomicFiles.Write(metadata, s => JsonSerializer.Serialize(s, state with { Uses = chosen.NextUses }));
        var result = ReFS.CloneFile(chosen.Path, target, options, cancellationToken);
        if (result.ReferenceLimitFallbacks > 0)
        {
            // The clone is already visible. A failed hint update must not turn a successful copy into a failed one.
            try { AtomicFiles.Write(metadata, s => JsonSerializer.Serialize(s, state with { Uses = threshold })); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new(result, chosen.Rotated, chosen.Bytes);
    }

    internal static (string Path, int NextUses, bool Rotated, long Bytes) Select(
        string original, string replica, int uses, int threshold, CancellationToken ct)
    {
        string temporary = replica + ".pending";
        if (uses < threshold) return (File.Exists(replica) ? replica : original, uses + 1, false, 0);
        File.Delete(temporary); // Only called with the private directory locked. Reclaim an interrupted copy.
        try
        {
            var copy = ReFS.CloneFile(original, temporary, new() { Mode = CloneMode.PhysicalCopy }, ct);
            if (ReFS.HashFile(original, ct) != ReFS.HashFile(temporary, ct)) throw new IOException("Rotation verification failed.");
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, replica, overwrite: true);
            return (replica, 1, true, copy.CopiedBytes);
        }
        finally { File.Delete(temporary); }
    }
}

public static partial class ReFS
{
    // These directories are reserved for library-managed data. Refuse pre-existing links in the path.
    internal static string PrivateDirectory(string path)
    {
        string full = Full(path);
        if (Path.GetDirectoryName(full) == null) throw new ArgumentException("A private directory cannot be a volume root.", nameof(path));
        var parts = new Stack<string>();
        string parent = full;
        while (!Directory.Exists(parent))
        {
            parts.Push(parent);
            parent = Path.GetDirectoryName(parent) ?? throw new DirectoryNotFoundException(full);
        }
        NoLinks(parent);
        while (parts.TryPop(out var next))
        {
            // A single open-if checks every component in the kernel. Walking the whole chain
            // again for every new child makes staging a deep subtree quadratic in path probes.
            if (OperatingSystem.IsWindows() && Native.TryEnsureStoreDirectory(next)) continue;
            Directory.CreateDirectory(next);
            NoLinks(next);
        }
        return full;
    }
}
