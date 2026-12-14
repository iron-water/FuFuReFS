using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

// Only the first delta on a fork needs a vector. Subsequent deltas inherit it through their storage parent.
internal sealed record ForkTracking(Guid RootId, UsnCursor? Cursor, byte[]? ParentIds);

internal sealed class ForkBaseline
{
    private readonly ConcurrentDictionary<string, Guid> created = new(ReFS.PathComparer);
    private readonly UsnCursor start;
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

    private ForkBaseline(Revision basis, DirectoryIndex index, Guid rootId, UsnCursor start) =>
        (Basis, Index, this.rootId, this.start) = (basis, index, rootId, start);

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

    // The store's read-only, verified payloads are the only sources eligible for hash reuse.
    internal void CheckSource(FileInfo source)
    {
        if (!source.IsReadOnly) invalidSource = true;
    }

    // Bind to the exclusive CreateNew handle. An enumeration alone cannot distinguish same-name replacements.
    internal void Copied(string path, Guid? id) => created[path] = id ?? Guid.Empty;

    internal string Complete(Binding state, CancellationToken ct, out int records)
    {
        if (invalidSource || state.Current != Basis.Id || state.Identity != rootId || created.Count != Index.FileCount)
            throw new InvalidDataException("Fork identity or selection changed.");
        // Freeze the high-water mark BEFORE checking the tree. Every later write remains visible to Scan.
        using var journal = new ChangeJournal(state.Root);
        const uint create = 0x100, close = 0x80000000, basicInfo = 0x8000, data = 0x7;
        var closed = new HashSet<Guid>(Index.FileCount);
        var files = new HashSet<Guid>(created.Values);
        if (files.Count != Index.FileCount || files.Contains(Guid.Empty)) throw new InvalidDataException("Missing or ambiguous copy identity.");
        records = journal.Read(start, (change, _) =>
        {
            if (!files.Contains(change.FileId)) return;
            if (Reused) throw new InvalidDataException("Returned copy changed before adoption.");
            // The exclusive copy accumulates CREATE, writes and timestamps through its first CLOSE.
            // Attributes may be restored afterwards. Never discard later data writes, even with restored mtime.
            if (closed.Contains(change.FileId))
            {
                if ((change.Reason & ~(basicInfo | close)) != 0) throw new InvalidDataException("File changed during fork.");
                return;
            }
            if ((change.Reason & create) == 0 || (change.Reason & ~(create | close | basicInfo | data)) != 0)
                throw new InvalidDataException("Unexpected journal record during fork.");
            if ((change.Reason & close) != 0) closed.Add(change.FileId);
        }, ct);
        if (!Reused && closed.Count != files.Count) throw new InvalidDataException("Incomplete copy journal.");

        var ids = new Dictionary<string, Guid>(Index.Items.Count, ReFS.PathComparer);
        var directories = new Stack<string>();
        directories.Push("");
        while (directories.TryPop(out var dir))
        {
            string folder = Path.Combine(state.Root, dir);
            ReFS.NoLinks(folder);
            DirectoryIdentities.Visit(folder, info =>
            {
                string path = Path.Combine(dir, info.Name);
                if (info.Id is not Guid id || id == Guid.Empty || id == rootId || !ids.TryAdd(path, id) ||
                    !Index.Items.TryGetValue(path, out var item) || item.Path != path || !Matches(path, item, info, id))
                    throw new InvalidDataException("Fork entry changed: " + path);
                if (info.Directory) directories.Push(path);
            }, ct);
        }
        if (ids.Count != Index.Items.Count || Native.FileIdentity(state.Root) != rootId)
            throw new InvalidDataException("Fork tree changed during delivery.");

        // The checksummed, temporary binding is consumed by the first successful checkpoint. No sidecar to orphan.
        using var stream = new MemoryStream(checked(256 + 16 * ids.Count));
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(state.Current.Key);
        writer.Write(rootId.ToByteArray());
        writer.Write(Basis.PolicyVersion);
        writer.Write(journal.Cursor.VolumeId);
        writer.Write(journal.Cursor.JournalId);
        writer.Write(journal.Cursor.NextUsn);
        Span<byte> bytes = stackalloc byte[16];
        foreach (var entry in Index.Tree().Entries)
        {
            ids[entry.RelativePath].TryWriteBytes(bytes);
            writer.Write(bytes);
        }
        var body = stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
        return Convert.ToHexString(SHA256.HashData(body)) + Convert.ToBase64String(body);

        bool Matches(string path, Item item, DirectoryIdentities.Entry info, Guid id)
        {
            var entry = item.Entry;
            if (info.Link) return ReFS.CaptureLink(state.Root, path, info.Attributes.HasFlag(FileAttributes.Directory), null) ==
                (entry with { FileId = null, SnapshotOnly = false });
            const FileAttributes flags = FileAttributes.Archive | FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReadOnly;
            if ((info.Attributes & flags) != (item.Attributes & flags)) return false;
            if (info.Directory) return entry.Kind == EntryKind.Directory;
            return entry.Kind == EntryKind.File && created.TryGetValue(path, out var copied) && copied == id &&
                entry.Length == info.Length && entry.LastWriteUtcTicks == info.UtcTicks;
        }
    }

    internal static Revision Restore(Binding state, Revision basis, DirectoryIndex index, string policyVersion)
    {
        if (state.ForkSeed is not { Length: > 64 } seed || !state.Owned || state.Identity == null ||
            state.Current != basis.Id || basis.PolicyVersion != policyVersion) return basis;
        try
        {
            var payload = Convert.FromBase64String(seed[64..]);
            if (!seed.AsSpan(0, 64).SequenceEqual(Convert.ToHexString(SHA256.HashData(payload)))) return basis;
            using var reader = new BinaryReader(new MemoryStream(payload));
            if (reader.ReadString() != basis.Id.Key || new Guid(reader.ReadBytes(16)) != state.Identity ||
                reader.ReadString() != policyVersion) return basis;
            var cursor = new UsnCursor(reader.ReadString(), reader.ReadUInt64(), reader.ReadInt64());
            var ids = payload[(int)reader.BaseStream.Position..];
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
