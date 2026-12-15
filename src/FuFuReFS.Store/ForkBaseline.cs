using System.Runtime.InteropServices;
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
    private bool invalidSource;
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

    private Guid[] Verify(Binding state, CancellationToken ct, out int records, out UsnCursor horizon)
    {
        if (invalidSource || state.Current != Basis.Id || state.Identity != rootId || slots.Count != Index.Items.Count)
            throw new InvalidDataException("Fork identity or selection changed.");
        // Freeze the high-water mark BEFORE checking the tree. Every later write remains visible to Scan.
        using var journal = new ChangeJournal(state.Root);
        horizon = journal.Cursor;
        const uint create = 0x100, close = 0x80000000, basicInfo = 0x8000, data = 0x7;
        int closed = 0;
        var files = new Dictionary<Guid, bool>(Index.FileCount);
        foreach (var value in created)
            if (value != Guid.Empty && !files.TryAdd(value, false)) throw new InvalidDataException("Ambiguous copy identity.");
        if (files.Count != Index.FileCount) throw new InvalidDataException("Missing copy identity.");
        records = journal.Read(start, (change, _) =>
        {
            if (!files.TryGetValue(change.FileId, out bool alreadyClosed)) return;
            if (Reused) throw new InvalidDataException("Returned copy changed before adoption.");
            // The exclusive copy accumulates CREATE, writes and timestamps through its first CLOSE.
            // Attributes may be restored afterwards. Never discard later data writes, even with restored mtime.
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

        var ids = new Guid[slots.Count];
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
                    ids[slot] != Guid.Empty || !Index.Items.TryGetValue(path, out var item) || item.Path != path ||
                    !Matches(path, item, info, id, slot)) throw new InvalidDataException("Fork entry changed: " + path);
                ids[slot] = id;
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

    internal string Complete(Binding state, CancellationToken ct, out int records)
    {
        var ids = Verify(state, ct, out records, out var horizon);
        // The checksummed, temporary binding is consumed by the first successful checkpoint. No sidecar to orphan.
        using var stream = new MemoryStream(checked(256 + 16 * ids.Length));
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(state.Current.Key);
        writer.Write(rootId.ToByteArray());
        writer.Write(Basis.PolicyVersion);
        writer.Write(horizon.VolumeId);
        writer.Write(horizon.JournalId);
        writer.Write(horizon.NextUsn);
        // Windows GUID layout equals Guid.TryWriteBytes on little-endian systems.
        if (BitConverter.IsLittleEndian) writer.Write(MemoryMarshal.AsBytes(ids.AsSpan()));
        else foreach (var id in ids) writer.Write(id.ToByteArray());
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
            var cursor = new UsnCursor(reader.ReadString(), reader.ReadUInt64(), reader.ReadInt64());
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
    internal Binding FinishFork(Binding state, ForkBaseline? fork, CancellationToken ct)
    {
        if (fork == null) return state;
        using var meter = Measure(StorePhase.BindFork);
        try
        {
            string seed = fork.Complete(state, ct, out int records);
            if (meter != null) meter.JournalRecords = records;
            return state with { ForkSeed = seed };
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e))
        {
            if (fork.Reused) throw new IOException("Returned workspace lost its identity proof.", e);
            if (meter != null) meter.FallbackReason = e.Message;
            return state;
        }
    }
}
