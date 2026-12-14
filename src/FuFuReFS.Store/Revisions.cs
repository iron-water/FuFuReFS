using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace FuFuReFS.Store;

// Mutable only inside one workspace's serialized checkpoint operation. Reopen replays a bounded journal.
internal sealed class DirectoryIndex
{
    internal Dictionary<string, Item> Items { get; } = new(ReFS.PathComparer);
    internal Dictionary<Guid, string> Names { get; } = [];
    internal Dictionary<string, HashSet<string>> Children { get; } = new(ReFS.PathComparer);
    internal bool Ambiguous { get; private set; }
    private TreeManifest? tree;
    internal int FileCount { get; private set; }
    internal int InternalLinks { get; private set; }
    internal long Bytes { get; private set; }
    internal void Set(string path, Item? item)
    {
        tree = null;
        var parent = Path.GetDirectoryName(path)!;
        if (Items.Remove(path, out var old))
        {
            if (old.Entry.FileId is Guid prior) Names.Remove(prior);
            if (old.Entry.InternalAbsolute) InternalLinks--;
            var siblings = Children[parent];
            siblings.Remove(path);
            if (siblings.Count == 0) Children.Remove(parent);
            if (old.Entry.Kind == EntryKind.File) { FileCount--; Bytes -= old.Entry.Length; }
        }
        if (item == null) return;
        Items.Add(path, item);
        if (item.Entry.InternalAbsolute) InternalLinks++;
        if (item.Entry.Kind == EntryKind.File) { FileCount++; Bytes = checked(Bytes + item.Entry.Length); }
        if (!Children.TryGetValue(parent, out var names)) Children[parent] = names = new(ReFS.PathComparer);
        names.Add(path);
        if (item.Entry.FileId is Guid id && !Names.TryAdd(id, path)) Ambiguous = true;
    }
    internal TreeManifest Tree() => tree ??= new(Items.Values.Select(i => i.Entry).ToArray(), true);
}

public sealed partial class SnapshotStore
{
    private static ReadOnlySpan<byte> Magic => "FFGEN\x02"u8;
    private sealed record LegacyRevision(GenerationId Id, GenerationId? Parent, int Depth, UsnCursor? Cursor,
        Guid? RootId, string PolicyVersion, Item[] Updates, string[] Removed);

    private string ManifestPath(GenerationId id) => Path.Combine(Generation(id), "manifest.bin");
    private string ExpiredPath(GenerationId id) => Path.Combine(Generation(id), "data.reclaimed");
    private string CutPath(GenerationId id) => Path.Combine(Generation(id), "history.cut");
    internal Revision ReadRevision(GenerationId id) => ReadManifest(id, false, out _);
    private Revision ReadManifest(GenerationId id, bool upgrading, out bool legacy)
    {
        string path = ManifestPath(id);
        ReFS.NoLinks(path);
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[6], expected = stackalloc byte[32];
        stream.ReadExactly(header);
        stream.ReadExactly(expected);
        legacy = upgrading && header.SequenceEqual("FFGEN\x01"u8);
        if ((!legacy && !header.SequenceEqual(Magic)) || !SHA256.HashData(stream).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Invalid checkpoint header or checksum.");
        stream.Position = 38;
        using var data = new BrotliStream(stream, CompressionMode.Decompress);
        Revision? r;
        if (legacy)
        {
            var old = JsonSerializer.Deserialize<LegacyRevision>(data) ?? throw new InvalidDataException(path);
            r = new(old.Id, old.Parent, old.Depth, old.Cursor, old.RootId, old.PolicyVersion, old.Updates, old.Removed,
                old.Parent is { } p ? [p] : [], File.GetLastWriteTimeUtc(path), old.Parent == null);
        }
        else r = JsonSerializer.Deserialize<Revision>(data);
        if (r == null || r.Id != id || r.Depth < 0 || (r.Depth == 0) != (r.StorageParent == null) ||
            r.StorageParent == id || r.Updates == null || r.Removed == null || r.CreatedUtc.Kind != DateTimeKind.Utc ||
            r.LogicalParents is null or { Length: > 2 } || r.LogicalParents.Contains(id) ||
            (r.LogicalParents.Length == 2 && r.LogicalParents[0] == r.LogicalParents[1]) ||
            (r.HistoryTruncated && r.LogicalParents.Length != 0))
            throw new InvalidDataException("Invalid generation chain.");
        foreach (var parent in r.LogicalParents) _ = parent.Key;
        return r;
    }

    internal DirectoryIndex Load(GenerationId id) => Load(ReadRevision(id));
    private DirectoryIndex Load(Revision tip)
    {
        var chain = new Stack<Revision>();
        var r = tip;
        while (true)
        {
            if (chain.TryPeek(out var child) && child.Depth != r.Depth + 1) throw new InvalidDataException("Broken generation chain.");
            chain.Push(r);
            if (r.StorageParent is not { } parent) break;
            r = ReadRevision(parent);
        }
        var index = new DirectoryIndex();
        foreach (var part in chain)
        {
            foreach (string path in part.Removed) index.Set(ReFS.CheckedRelative(path), null);
            // Remove every old identity before rebinding swaps, moves and same-name replacements.
            if (part.StorageParent != null)
                foreach (var item in part.Updates) index.Set(ReFS.CheckedRelative(item.Path), null);
            foreach (var item in part.Updates)
            {
                if (!Enum.IsDefined(item.Policy) || item.Policy == EntryPolicy.Exclude || item.Path != ReFS.CheckedRelative(item.Path) ||
                    (item.Entry.Kind == EntryKind.File) != item.Owner.HasValue) throw new InvalidDataException("Malformed stored item.");
                if (item.Owner is { } owner) _ = owner.Key;
                if (item.OwnerPath != null && (!item.Owner.HasValue || item.OwnerPath != ReFS.CheckedRelative(item.OwnerPath)))
                    throw new InvalidDataException("Invalid owner path.");
                index.Set(item.Path, item);
            }
        }
        _ = index.Tree(); // Validates parent kinds, relative paths, hash fields and internal links.
        return index;
    }
    internal string Source(Item item) => Path.Combine(Generation(item.Owner!.Value), "files", ReFS.CheckedRelative(item.SourcePath));
    public TreeManifest Manifest(GenerationId id)
    {
        using var access = Enter();
        return Load(id).Tree();
    }
    public void ExportJsonLines(GenerationId id, Stream destination)
    {
        using var access = Enter();
        foreach (var item in Load(id).Items.Values.OrderBy(x => x.Path, StringComparer.Ordinal))
        {
            JsonSerializer.Serialize(destination, item);
            destination.WriteByte((byte)'\n');
        }
    }
    /// <summary>Visit an immutable snapshot with one index load. The stream is valid only during the callback.</summary>
    public void VisitFiles(GenerationId id, Action<TreeEntry, Stream> visit, Func<TreeEntry, bool>? include = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(visit);
        using var access = Enter(ct);
        var index = LoadAvailable(id);
        foreach (var item in index.Items.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Entry.Kind != EntryKind.File || include?.Invoke(item.Entry) == false) continue;
            string file = Source(item);
            ReFS.NoLinks(file);
            using var input = File.OpenRead(file);
            visit(item.Entry, input);
        }
    }
    public Stream OpenRead(GenerationId id, string path)
    {
        using var access = Enter();
        if (!LoadAvailable(id).Items.TryGetValue(ReFS.CheckedRelative(path), out var item) || item.Entry.Kind != EntryKind.File)
            throw new FileNotFoundException(path);
        string file = Source(item);
        ReFS.NoLinks(file);
        return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    // Staging keeps partial generations invisible. Only explicit history truncation rewrites a published v2 manifest.
    private void Save(Revision revision, Action<Item,string> writeFile, CancellationToken ct) =>
        Stage(revision.Id, stage =>
        {
            var files = revision.Updates.Where(i => i.Owner == revision.Id).ToArray();
            Parallel.ForEach(files, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Options.CloneOptions.MaxParallelism }, item =>
            {
                string dest = Path.Combine(stage, "files", ReFS.CheckedRelative(item.Path));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                writeFile(item, dest);
                if (ReFS.HashFile(dest, ct) != item.Entry.Sha256) throw new IOException("File changed during checkpoint: " + item.Path);
                File.SetAttributes(dest, File.GetAttributes(dest) | FileAttributes.ReadOnly);
            });
            return revision;
        }, ct);

    private bool Stage(GenerationId id, Func<string, Revision?> build, CancellationToken ct)
    {
        string path = Generation(id), stage = path + ".building";
        Native.NewDirectory(stage);
        try
        {
            var revision = build(stage);
            if (revision == null) return false;
            ct.ThrowIfCancellationRequested();
            WriteManifest(Path.Combine(stage, "manifest.bin"), revision);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, path);
            return true;
        }
        finally { if (Directory.Exists(stage)) ReFS.DeleteDirectory(stage); }
    }
    internal CloneOptions FileOptions => new()
    {
        Mode = Options.CloneOptions.Mode, SmallFileBytes = Options.CloneOptions.SmallFileBytes,
        CopyBufferBytes = Options.CloneOptions.CopyBufferBytes, PreserveTimestamps = true
    };
    internal static Guid? Identity(string path) => OperatingSystem.IsWindows() ? Native.FileIdentity(path) : null;
}
