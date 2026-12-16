using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

// Only the first delta on a fork needs a vector. Subsequent deltas inherit it through their storage parent.
internal sealed record ForkTracking(Guid RootId, UsnCursor? Cursor, byte[]? ParentIds);

internal sealed class ForkBaseline
{
    // Immutable slot map is safe for concurrent reads. Each copy owns exactly one element.
    private readonly Dictionary<string, int> slots;
    private readonly Guid[] created;
    private UsnCursor start;
    private readonly Guid rootId;
    internal Guid RootId => rootId;
    private bool invalidSource;
    // Bound each journal window while materializing large forks, without a background reader or
    // any volume configuration change. Partial windows are never themselves a deliverable proof.
    internal const int JournalBatch = 16_384;
    private Dictionary<Guid, bool>? fileStates;
    private int closed, priorRecords;
    private string? batchFailure;
    internal bool Reused { get; private set; }

    // The return path verified these IDs against the previous lease and restored all dirty files.
    internal void Recycled(string path, Guid identity)
    {
        Reused = true;
        Copied(path, identity);
    }
    internal Revision Basis { get; }
    internal DirectoryIndex Index { get; }

    private ForkBaseline(Revision basis, DirectoryIndex index, Guid rootId, UsnCursor start)
    {
        (Basis, Index, this.rootId, this.start) = (basis, index, rootId, start);
        var entries = index.Tree().Entries;
        slots = new(entries.Count, ReFS.PathComparer);
        created = new Guid[entries.Count];
        for (int i = 0; i < entries.Count; i++) slots.Add(entries[i].RelativePath, i);
    }

    internal static ForkBaseline? Begin(string root, Revision basis, DirectoryIndex index, StoreOptions options)
    {
        if (!OperatingSystem.IsWindows() || basis.PolicyVersion != options.PolicyVersion || index.Ambiguous) return null;
        try
        {
            using var journal = new ChangeJournal(root);
            return new(basis, index, Native.FileIdentity(root), journal.Cursor);
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e)) { return null; }
    }

    // Read metadata on the same opened handle that supplied the bytes. Writable payloads force a full scan.
    internal void Copied(string path, Guid? id, bool readOnly = true)
    {
        if (!readOnly) invalidSource = true;
        created[slots[path]] = id ?? Guid.Empty;
    }

    // Carry the original journal horizon across a trusted private roll-forward. Recheck retained files
    // over the entire interval and explicitly verify replacement bytes before trusting their new IDs.
    internal ForkBaseline Advance(string path, Revision next, DirectoryIndex replaced, CancellationToken ct)
    {
        if (Native.FileIdentity(path) != rootId || next.PolicyVersion != Basis.PolicyVersion)
            throw new InvalidDataException("Pool identity or policy changed during advance.");
        using var journal = new ChangeJournal(path);
        var result = new ForkBaseline(next, Index, rootId, journal.Cursor) { Reused = true };
        var retained = new HashSet<Guid>();
        foreach (var item in Index.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Kind != EntryKind.File) continue;
            if (replaced.Items.ContainsKey(item.Path))
            {
                string file = Path.Combine(path, item.Path);
                ReFS.NoLinks(file);
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                if (Native.TryFileIdentity(input.SafeFileHandle) is not Guid id ||
                    ReFS.HashFile(input, ct, out _) != item.Entry.Sha256)
                    throw new InvalidDataException("Invalid replacement during advance.");
                result.Recycled(item.Path, id);
            }
            else
            {
                var id = created[slots[item.Path]];
                if (id == Guid.Empty || !retained.Add(id)) throw new InvalidDataException("Invalid retained identity.");
                result.Recycled(item.Path, id);
            }
        }
        journal.Read(start, (change, _) =>
        {
            if (retained.Contains(change.FileId)) throw new InvalidDataException("Retained file changed during advance.");
        }, ct);
        return result;
    }

    // Before changing a private copy, prove its original creation (or the last return) once.
    // Carry the frozen high-water mark, not a cursor taken after validation, into Advance.
    // The existing per-file slots already contain the verified IDs. No temporary binding is needed.
    internal void VerifyForAdvance(Binding state, CancellationToken ct)
    {
        _ = Verify(state, ct, out _, out var horizon);
        start = horizon;
        Reused = true;
    }

    // Called between joined copy batches, including partial/deferred ones. A previously closed
    // identity stays in the dictionary so any later write still invalidates the entire proof.
    internal void ObserveCopies(string root, ReadOnlySpan<Item> copies, CancellationToken ct)
    {
        if (batchFailure != null || invalidSource || Index.FileCount <= JournalBatch) return;
        try
        {
            var states = fileStates ??= new(Index.FileCount);
            foreach (var copy in copies)
            {
                var id = created[slots[copy.Path]];
                if (id == Guid.Empty || !states.TryAdd(id, false)) throw new InvalidDataException("Missing or duplicate copy identity.");
            }
            if (states.Count - closed < JournalBatch) return;
            using var journal = new ChangeJournal(root);
            priorRecords += CheckCopies(journal, ct);
            start = journal.Cursor;
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            // Ordinary cold forks may proceed without a seed. Never resume after an unproved interval.
            batchFailure = e.Message;
            fileStates = null;
        }
    }

    private int CheckCopies(ChangeJournal journal, CancellationToken ct)
    {
        var files = fileStates!;
        const uint create = 0x100, close = 0x80000000, basicInfo = 0x8000, data = 0x7;
        int records = journal.Read(start, (change, _) =>
        {
            if (!files.TryGetValue(change.FileId, out bool alreadyClosed)) return;
            if (Reused) throw new InvalidDataException("Returned copy changed before adoption.");
            // The exclusive copy accumulates CREATE, writes and timestamps through its first CLOSE.
            if (alreadyClosed)
            {
                if ((change.Reason & ~(basicInfo | close)) != 0) throw new InvalidDataException("File changed during fork.");
                return;
            }
            if ((change.Reason & create) == 0 || (change.Reason & ~(create | close | basicInfo | data)) != 0)
                throw new InvalidDataException("Unexpected journal record during fork.");
            if ((change.Reason & close) != 0)
            {
                files[change.FileId] = true;
                closed++;
            }
        }, ct);
        if (!Reused && closed != files.Count) throw new InvalidDataException("Incomplete copy journal.");
        return records;
    }

    private byte[] Verify(Binding state, CancellationToken ct, out int records, out UsnCursor horizon)
    {
        if (invalidSource || state.Current != Basis.Id || state.Identity != rootId || slots.Count != Index.Items.Count)
            throw new InvalidDataException("Fork identity or selection changed.");
        // Freeze the high-water mark BEFORE checking the tree. Every later write remains visible to Scan.
        using var journal = new ChangeJournal(state.Root);
        horizon = journal.Cursor;
        if (batchFailure != null) throw new InvalidDataException(batchFailure);
        if (fileStates == null)
        {
            fileStates = new(Index.FileCount);
            foreach (var value in created)
                if (value != Guid.Empty && !fileStates.TryAdd(value, false)) throw new InvalidDataException("Ambiguous copy identity.");
        }
        if (fileStates.Count != Index.FileCount) throw new InvalidDataException("Missing copy identity.");
        records = priorRecords + CheckCopies(journal, ct);

        var ids = new byte[checked(16 * slots.Count)];
        int visited = 0;
        var directories = new Stack<string>();
        directories.Push("");
        while (directories.TryPop(out var dir))
        {
            string folder = Path.Combine(state.Root, dir);
            DirectoryIdentities.Visit(folder, info =>
            {
                string path = Path.Combine(dir, info.Name);
                if (info.Id is not Guid id || id == Guid.Empty || id == rootId || !slots.TryGetValue(path, out int slot) ||
                    new Guid(ids.AsSpan(slot * 16, 16)) != Guid.Empty || !Index.Items.TryGetValue(path, out var item) || item.Path != path ||
                    !Matches(path, item, info, id, slot)) throw new InvalidDataException("Fork entry changed: " + path);
                id.TryWriteBytes(ids.AsSpan(slot * 16));
                visited++;
                if (info.Directory) directories.Push(path);
            }, ct, rejectLinks: true);
        }
        if (visited != Index.Items.Count || Native.FileIdentity(state.Root) != rootId)
            throw new InvalidDataException("Fork tree changed during delivery.");

        return ids;

        bool Matches(string path, Item item, DirectoryIdentities.Entry info, Guid id, int slot)
        {
            var entry = item.Entry;
            if (info.Link) return ReFS.CaptureLink(state.Root, path, info.Attributes.HasFlag(FileAttributes.Directory), null) ==
                (entry with { FileId = null, SnapshotOnly = false });
            const FileAttributes flags = FileAttributes.Archive | FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReadOnly;
            if ((info.Attributes & flags) != (item.Attributes & flags)) return false;
            if (info.Directory) return entry.Kind == EntryKind.Directory;
            return entry.Kind == EntryKind.File && created[slot] == id &&
                entry.Length == info.Length && entry.LastWriteUtcTicks == info.UtcTicks;
        }
    }

    private Revision Bind(byte[] ids, UsnCursor horizon)
    {
        if (!Index.BindIdentities(ids, rootId)) throw new InvalidDataException("Invalid fork identities.");
        Index.PendingIds = ids;
        return Basis with { RootId = rootId, Cursor = horizon, Fork = null };
    }

    // Warm builds can do the full directory walk while the tree is still private. The idle proof
    // starts at the horizon frozen before that walk. Adoption must bridge it and write a fresh seed.
    internal RecycleProof PrepareIdle(string path, int limit, CancellationToken ct, out int records)
    {
        var state = new Binding(path, true, Basis.Id, Basis.Id, rootId);
        var ids = Verify(state, ct, out records, out var horizon);
        return new(Bind(ids, horizon), Index, limit);
    }

    internal Binding Complete(Binding state, CancellationToken ct, out int records, bool bindNow, out Revision? bound)
    {
        var ids = Verify(state, ct, out records, out var horizon);
        var seed = Encode(state, Basis.PolicyVersion, horizon, ids);
        bound = bindNow ? Bind(ids, horizon) : null;
        return state with { ForkSeed = seed, ForkJournalBytes = horizon.MaximumSize };
    }

    internal static string Encode(Binding state, string policy, UsnCursor horizon, ReadOnlySpan<byte> ids)
    {
        // The checksummed, temporary binding is consumed by the first successful checkpoint. No sidecar to orphan.
        using var stream = new MemoryStream(checked(256 + ids.Length));
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(state.Current.Key);
        writer.Write(state.Identity!.Value.ToByteArray());
        writer.Write(policy);
        writer.Write(horizon.VolumeId);
        writer.Write(horizon.JournalId);
        writer.Write(horizon.NextUsn);
        writer.Write(ids);
        var body = stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
        return Convert.ToHexString(SHA256.HashData(body)) + Convert.ToBase64String(body);
    }

    internal static Revision Restore(Binding state, Revision basis, DirectoryIndex index, string policyVersion)
    {
        if (state.ForkSeed is not { Length: > 64 } seed || !state.Owned || state.Identity == null ||
            state.Current != basis.Id || basis.PolicyVersion != policyVersion) return basis;
        try
        {
            var encoded = seed.AsSpan(64);
            var payload = new byte[encoded.Length / 4 * 3];
            if (!Convert.TryFromBase64Chars(encoded, payload, out int size) ||
                !seed.AsSpan(0, 64).SequenceEqual(Convert.ToHexString(SHA256.HashData(payload.AsSpan(0, size))))) return basis;
            using var reader = new BinaryReader(new MemoryStream(payload, 0, size, writable: false));
            if (reader.ReadString() != basis.Id.Key || new Guid(reader.ReadBytes(16)) != state.Identity ||
                reader.ReadString() != policyVersion) return basis;
            var cursor = new UsnCursor(reader.ReadString(), reader.ReadUInt64(), reader.ReadInt64())
                { MaximumSize = state.ForkJournalBytes };
            var ids = payload[(int)reader.BaseStream.Position..size];
            if (!index.BindIdentities(ids, state.Identity.Value)) return basis;
            index.PendingIds = ids;
            return basis with { RootId = state.Identity, Cursor = cursor, Fork = null };
        }
        catch (Exception e) when (e is FormatException or IOException or ArgumentException) { return basis; }
    }
}

public sealed partial class SnapshotStore
{
    internal RecycleProof PrepareIdle(string path, ForkBaseline tracking, CancellationToken ct)
    {
        using var meter = Measure(StorePhase.BindFork);
        var proof = tracking.PrepareIdle(path, Options.JournalScanLimit, ct, out int records);
        if (meter != null) meter.JournalRecords = records;
        return proof;
    }

    internal Binding FinishFork(Binding state, ForkBaseline? fork, CancellationToken ct, out Revision? bound, bool bindNow = true)
    {
        bound = null;
        if (fork == null) return state;
        using var meter = Measure(StorePhase.BindFork);
        try
        {
            var result = fork.Complete(state, ct, out int records, bindNow, out bound);
            if (meter != null) meter.JournalRecords = records;
            return result;
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            if (fork.Reused) throw new IOException("Returned workspace lost its identity proof.", e);
            if (meter != null) meter.FallbackReason = e.Message;
            return state;
        }
    }
}
