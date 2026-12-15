using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FuFuReFS.Store;

/// <summary>
/// Batch reference reservations and proactive rotation for one generation directory.
/// Originals stay immutable in <c>files/</c>; counters, the private lock and physical replicas live in
/// <c>rotation/</c>. One state file is rewritten per reservation batch, never one file per source.
/// Replicas are immutable, uniquely named versioned copies with verified identical content. They are
/// append-only for the lifetime of the generation: a path handed out by an earlier call is never
/// overwritten or deleted, so readers and clones already using it cannot be disturbed. Collection of
/// the generation removes the whole directory. When the original nears the ReFS reference limit a
/// replica is prepared on a background worker before the limit is reached; if it is not ready in time
/// the reservation rotates synchronously under the same private lock.
/// </summary>
internal static class Rotation
{
    private const int StateVersion = 1;
    private const int LockRetryMilliseconds = 25;
    private const int MaxBackgroundPerBatch = 64;

    // One background preparation per source in the whole process. The state file disambiguates processes.
    private static readonly ConcurrentDictionary<string, byte> Scheduled = new(ReFS.PathComparer);
    // Bound physical copies so a batch that crosses the watermark cannot saturate the disk at once.
    private static readonly SemaphoreSlim WorkerGate = new(Math.Clamp(Environment.ProcessorCount, 1, 4));

    /// <summary>
    /// Reserves one clone use per destination and records its absolute source. Multiple destinations
    /// can share an owner path after a move. Sources are either <c>files/&lt;path&gt;</c> or a
    /// verified replica in <c>rotation/</c>. The reservation is persisted before the caller clones, so a
    /// crash can overcount (rotating early) but never hand out a source that was not fully written.
    /// </summary>
    internal static void Reserve(string generationDirectory, IEnumerable<Item> items,
        Dictionary<string, string> sources, int threshold, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationDirectory);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threshold);
        ct.ThrowIfCancellationRequested();

        string full = Path.GetFullPath(generationDirectory);
        string root = Path.GetPathRoot(full) == full ? full : Path.TrimEndingDirectorySeparator(full);
        ReFS.NoLinks(root);
        string files = Path.Combine(root, "files");
        if (!Directory.Exists(files)) throw new DirectoryNotFoundException("Generation directory has no files area: " + root);

        // Validate each physical source once, but charge every destination against its clone limit.
        var works = new List<Work>();
        var seen = new Dictionary<string, Work>(ReFS.PathComparer);
        foreach (var item in items)
        {
            string input = item.SourcePath;
            ArgumentException.ThrowIfNullOrWhiteSpace(input);
            if (Path.IsPathRooted(input)) throw new ArgumentException("Expected a generation-relative path: " + input, nameof(items));
            if (input.EndsWith(Path.DirectorySeparatorChar) || input.EndsWith(Path.AltDirectorySeparatorChar))
                throw new ArgumentException("Expected a file path, not a directory: " + input, nameof(items));
            string path = Path.GetFullPath(Path.Combine(files, input));
            if (!ReFS.Within(path, files)) throw new ArgumentException("Path escapes the generation files area: " + input, nameof(items));
            string key = Path.GetRelativePath(files, path);
            if (key == ".") throw new ArgumentException("Expected a file path: " + input, nameof(items));
            if (!seen.TryGetValue(key, out Work? work))
            {
                work = new Work(key, path);
                seen.Add(key, work);
                works.Add(work);
            }
            work.Destinations.Add(item.Path);
        }

        string rotation = Path.Combine(root, "rotation");
        ReFS.PrivateDirectory(rotation);
        string lockPath = Path.Combine(rotation, "rotation.lock");
        string statePath = Path.Combine(rotation, "state.json");
        var schedule = new List<(Work Work, RotationEntry Entry)>();
        var created = new List<string>();
        string token;

        using (var guard = Acquire(lockPath, create: true, ct))
        {
            // The generation may have been collected between the checks above and taking the lock.
            if (!Directory.Exists(files) || !Directory.Exists(rotation))
                throw new DirectoryNotFoundException("Generation directory is gone: " + root);

            var state = Load(statePath) ??
                new RotationState(StateVersion, Guid.NewGuid().ToString("N"), new Dictionary<string, RotationEntry>(ReFS.PathComparer));
            token = state.Token;
            try
            {
                ReadBatchIdentities(works, ct);
                foreach (Work work in works)
                {
                    ct.ThrowIfCancellationRequested();
                    var id = work.Identity ?? Identity(work.Path);
                    if (!state.Files.TryGetValue(work.Key, out RotationEntry? entry))
                        entry = new RotationEntry(id.Length, id.Timestamp, id.Id, 0, null, null);
                    else if (!SameSource(entry, id.Length, id.Timestamp, id.Id))
                        throw new InvalidDataException("The generation file changed after rotation state was created: " + work.Key);

                    foreach (string destination in work.Destinations)
                    {
                        (entry, string source) = Serve(entry, work, rotation, threshold, created, ct);
                        sources.Add(destination, source);
                    }
                    state.Files[work.Key] = entry;
                }

                ct.ThrowIfCancellationRequested();
                Save(statePath, state);
                created.Clear(); // The replicas are now owned by the persisted state.
                foreach (Work work in works)
                    if (schedule.Count < MaxBackgroundPerBatch && ShouldPrepare(state.Files[work.Key], threshold))
                        schedule.Add((work, state.Files[work.Key]));
            }
            catch
            {
                foreach (string path in created) TryDelete(path);
                throw;
            }
        }

        foreach ((Work work, RotationEntry entry) in schedule)
            Start(root, rotation, statePath, work, entry, token, threshold);
    }

    private static (RotationEntry Entry, string Source) Serve(RotationEntry entry, Work work, string rotation,
        int threshold, List<string> created, CancellationToken ct)
    {
        if (entry.Active is { } active)
        {
            if (Valid(rotation, active))
            {
                if (active.Uses < threshold)
                    return (entry with { Active = active with { Uses = active.Uses + 1 } }, ReplicaPath(rotation, active));
            }
            else
            {
                // The replica vanished or was altered. Earlier clones still own their bytes, but never trust it again.
                entry = entry with { Active = null };
            }
        }

        if (entry.Active is null && entry.Uses < threshold)
            return (entry with { Uses = entry.Uses + 1 }, work.Path);

        return Rotate(entry, work, rotation, created, ct);
    }

    private static (RotationEntry Entry, string Source) Rotate(RotationEntry entry, Work work, string rotation,
        List<string> created, CancellationToken ct)
    {
        // A background worker may have prepared the next replica before the old one was exhausted.
        if (entry.Next is { } next && Valid(rotation, next))
        {
            RotationReplica promoted = next with { Uses = 1 };
            return (entry with { Active = promoted, Next = null }, ReplicaPath(rotation, promoted));
        }
        if (entry.Next is not null) TryDelete(ReplicaPath(rotation, entry.Next));

        int version = (entry.Active?.Version ?? entry.Next?.Version ?? -1) + 1;
        string name = $"{Stem(work.Key)}.{version}.{Guid.NewGuid():N}.replica";
        string target = Path.Combine(rotation, name);
        // Reuse the proven single-file rotation primitive: physical copy, hash comparison, atomic publish.
        _ = RotatingCloneSource.Select(work.Path, target, int.MaxValue, 0, ct);
        created.Add(target);
        var info = new FileInfo(target);
        var replica = new RotationReplica(name, version, info.Length, info.LastWriteTimeUtc.Ticks, 1);
        return (entry with { Active = replica, Next = null }, target);
    }

    private static void Start(string root, string rotation, string statePath, Work work, RotationEntry expected,
        string token, int threshold)
    {
        string slot = root + "\0" + work.Key;
        if (!Scheduled.TryAdd(slot, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await WorkerGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // Participate in the same cross-process reader barrier as foreground forks.
                    var storeRoot = Path.GetDirectoryName(Path.GetDirectoryName(root))!;
                    using var lease = new FileStream(Path.Combine(storeRoot, "locks", "gc"), FileMode.Open, FileAccess.Read, FileShare.Read);
                    Prepare(rotation, statePath, work.Key, work.Path, token, expected, threshold);
                }
                finally { WorkerGate.Release(); }
            }
            catch (Exception)
            {
                // Best effort: the next reservation rotates synchronously if preparation fails.
            }
            finally { Scheduled.TryRemove(slot, out _); }
        });
    }

    /// <summary>
    /// Copies the original into a verified replica without holding the reservation lock, then publishes it
    /// as <c>Next</c> only if the same generation token, source identity and replica state are still current.
    /// The generation directory, lock and state are never (re)created, so a collected generation stays collected.
    /// </summary>
    private static void Prepare(string rotation, string statePath, string key, string original, string token,
        RotationEntry expected, int threshold)
    {
        string? owned = null;
        try
        {
            if (!Directory.Exists(rotation) || !File.Exists(statePath)) return;
            string lockPath = Path.Combine(rotation, "rotation.lock");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

            RotationReplica planned;
            RotationEntry? latest;
            using (var guard = Acquire(lockPath, create: false, timeout.Token))
            {
                RotationState? state = Load(statePath);
                if (state is null || state.Token != token || !state.Files.TryGetValue(key, out latest) || latest is null) return;
                if (!Needs(latest, expected, threshold)) return;
                int version = (latest.Active?.Version ?? latest.Next?.Version ?? -1) + 1;
                planned = new RotationReplica($"{Stem(key)}.{version}.{Guid.NewGuid():N}.replica", version, 0, 0, 0);
            }

            string target = Path.Combine(rotation, planned.Name);
            _ = RotatingCloneSource.Select(original, target, int.MaxValue, 0, CancellationToken.None);
            owned = target;
            var info = new FileInfo(target);
            RotationReplica prepared = planned with { Length = info.Length, Timestamp = info.LastWriteTimeUtc.Ticks };
            var identity = Identity(original);

            using (var guard = Acquire(lockPath, create: false, timeout.Token))
            {
                RotationState? state = Load(statePath);
                if (state is null || state.Token != token || !state.Files.TryGetValue(key, out RotationEntry? entry)) return;
                if (!SameSource(entry, identity.Length, identity.Timestamp, identity.Id)) return;
                if (!Needs(entry, latest, threshold) || entry.Next is not null) return;
                state.Files[key] = entry with { Next = prepared };
                Save(statePath, state);
                owned = null; // Now referenced by the persisted state.
            }
        }
        catch (Exception)
        {
            // The caller's reservation path still works; a failed preparation only costs a later synchronous copy.
        }
        finally
        {
            if (owned is not null) TryDelete(owned);
        }
    }

    private static bool Needs(RotationEntry entry, RotationEntry expected, int threshold) =>
        SameSource(entry, expected.Length, expected.Timestamp, expected.Id) &&
        entry.Active?.Name == expected.Active?.Name &&
        entry.Next is null &&
        ShouldPrepare(entry, threshold);

    private static bool ShouldPrepare(RotationEntry entry, int threshold) =>
        entry.Next is null && (entry.Active?.Uses ?? entry.Uses) >= threshold - Math.Max(1, threshold / 4);

    // A Windows directory read returns length, mtime and the same 128-bit file ID as the
    // per-file query. Consult only requested siblings, once, under the reservation lock.
    private static void ReadBatchIdentities(List<Work> works, CancellationToken ct)
    {
        const int threshold = 16;
        if (!OperatingSystem.IsWindows() || works.Count < threshold) return;
        foreach (var siblings in works.GroupBy(w => Path.GetDirectoryName(w.Path)!, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (siblings.Count() < threshold) continue;
            ReFS.NoLinks(siblings.Key);
            var requested = siblings.ToDictionary(w => Path.GetFileName(w.Path), StringComparer.Ordinal);
            try
            {
                // Do not walk a huge directory for a sparse reservation. Unseen files fall back individually.
                DirectoryIdentities.VisitWindows(siblings.Key, entry =>
                {
                    if (!requested.TryGetValue(entry.Name, out var work)) return;
                    if (entry.Link || entry.Directory || entry.Id == null || work.Identity != null)
                        throw new InvalidDataException("Invalid generation source: " + work.Path);
                    work.Identity = (entry.Length, entry.UtcTicks, entry.Id);
                }, ct, maxEntries: 4L * requested.Count);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 5 })
            {
                // File access does not require permission to list the parent. Preserve the per-file path.
                foreach (var work in siblings) work.Identity = null;
            }
        }
    }

    private static (long Length, long Timestamp, Guid? Id) Identity(string path)
    {
        ReFS.NoLinks(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Generation file is missing.", path);
        if (info.Attributes.HasFlag(FileAttributes.Directory)) throw new IOException("Expected a generation file: " + path);
        return (info.Length, info.LastWriteTimeUtc.Ticks, OperatingSystem.IsWindows() ? Native.FileIdentity(path) : null);
    }

    private static bool Valid(string rotation, RotationReplica replica)
    {
        string path = ReplicaPath(rotation, replica);
        try
        {
            ReFS.NoLinks(path);
            var info = new FileInfo(path);
            return info.Exists && !info.Attributes.HasFlag(FileAttributes.Directory) &&
                info.Length == replica.Length && info.LastWriteTimeUtc.Ticks == replica.Timestamp;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string ReplicaPath(string rotation, RotationReplica replica) => Path.Combine(rotation, replica.Name);

    private static string Stem(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static bool SameSource(RotationEntry entry, long length, long timestamp, Guid? id) =>
        entry.Length == length && entry.Timestamp == timestamp && entry.Id == id;

    private static RotationState? Load(string path)
    {
        if (!File.Exists(path)) return null;
        ReFS.NoLinks(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        RotationState state = JsonSerializer.Deserialize<RotationState>(stream) ??
            throw new InvalidDataException("Invalid rotation state: " + path);
        if (state.Version != StateVersion || string.IsNullOrEmpty(state.Token) || state.Files is null)
            throw new InvalidDataException("Unsupported rotation state: " + path);
        return state with { Files = new Dictionary<string, RotationEntry>(state.Files, ReFS.PathComparer) };
    }

    private static void Save(string path, RotationState state) =>
        AtomicFiles.Write(path, stream => JsonSerializer.Serialize(stream, state));

    /// <summary>
    /// Takes the private lock without a fixed deadline: a rotation may legitimately copy a large file while
    /// holding it. Collection and process exit release the OS handle, and <paramref name="ct"/> cancels waiters.
    /// <paramref name="create"/> false never resurrects a collected rotation directory or its lock file.
    /// </summary>
    private static FileStream Acquire(string path, bool create, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33)
            {
                Thread.Sleep(LockRetryMilliseconds);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class Work(string key, string path)
    {
        internal string Key { get; } = key;
        internal string Path { get; } = path;
        internal (long Length, long Timestamp, Guid? Id)? Identity { get; set; }
        internal List<string> Destinations { get; } = [];
    }
}

internal sealed record RotationReplica(string Name, int Version, long Length, long Timestamp, long Uses);

internal sealed record RotationEntry(long Length, long Timestamp, Guid? Id, long Uses,
    RotationReplica? Active, RotationReplica? Next);

internal sealed record RotationState(int Version, string Token, Dictionary<string, RotationEntry> Files);
