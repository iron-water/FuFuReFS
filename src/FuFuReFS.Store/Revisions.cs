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
    internal long Bytes { get; private set; }
    internal void Set(string path, Item? item)
    {
        tree = null;
        var parent = Path.GetDirectoryName(path)!;
        if (Items.Remove(path, out var old))
        {
            if (old.Entry.FileId is Guid prior) Names.Remove(prior);
            Children[parent].Remove(path);
            if (old.Entry.Kind == EntryKind.File) { FileCount--; Bytes -= old.Entry.Length; }
        }
        if (item == null) return;
        Items.Add(path, item);
        if (item.Entry.Kind == EntryKind.File) { FileCount++; Bytes = checked(Bytes + item.Entry.Length); }
        if (!Children.TryGetValue(parent, out var names)) Children[parent] = names = new(ReFS.PathComparer);
        names.Add(path);
        if (item.Entry.FileId is Guid id && !Names.TryAdd(id, path)) Ambiguous = true;
    }
    internal TreeManifest Tree() => tree ??= new(Items.Values.Select(i => i.Entry).ToArray(), true);
}

public sealed partial class SnapshotStore
{
    private static ReadOnlySpan<byte> Magic => "FFGEN\x01"u8;
    internal Revision ReadRevision(GenerationId id)
    {
        string path = Path.Combine(Generation(id), "manifest.bin");
        ReFS.NoLinks(path);
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[6], expected = stackalloc byte[32];
        stream.ReadExactly(header);
        stream.ReadExactly(expected);
        if (!header.SequenceEqual(Magic) || !SHA256.HashData(stream).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Invalid checkpoint header or checksum.");
        stream.Position = 38;
        using var data = new BrotliStream(stream, CompressionMode.Decompress);
        var r = JsonSerializer.Deserialize<Revision>(data);
        if (r == null || r.Id != id || r.Depth < 0 || (r.Depth == 0) != (r.Parent == null))
            throw new InvalidDataException("Invalid generation chain.");
        return r;
    }

    internal DirectoryIndex Load(GenerationId id)
    {
        var chain = new Stack<Revision>();
        while (true)
        {
            var r = ReadRevision(id);
            if (chain.TryPeek(out var child) && child.Depth != r.Depth + 1) throw new InvalidDataException("Broken generation chain.");
            chain.Push(r);
            if (r.Parent is not { } parent) break;
            id = parent;
        }
        var index = new DirectoryIndex();
        foreach (var part in chain)
        {
            foreach (string path in part.Removed) index.Set(ReFS.CheckedRelative(path), null);
            foreach (var item in part.Updates)
            {
                if (!Enum.IsDefined(item.Policy) || item.Policy == EntryPolicy.Exclude || item.Path != ReFS.CheckedRelative(item.Path) ||
                    (item.Entry.Kind == EntryKind.File) != item.Owner.HasValue) throw new InvalidDataException("Malformed stored item.");
                if (item.Owner is { } owner) _ = owner.Key;
                index.Set(item.Path, item);
            }
        }
        _ = index.Tree(); // Validates parent kinds, relative paths, hash fields and internal links.
        return index;
    }
    internal string Source(Item item) => Path.Combine(Generation(item.Owner!.Value), "files", ReFS.CheckedRelative(item.Path));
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
        var index = Load(id);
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
        if (!Load(id).Items.TryGetValue(ReFS.CheckedRelative(path), out var item) || item.Entry.Kind != EntryKind.File)
            throw new FileNotFoundException(path);
        string file = Source(item);
        ReFS.NoLinks(file);
        return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    // A completed revision never changes. A crash before the rename leaves only unreferenced staging data.
    private void Save(Revision revision, Action<Item,string> writeFile, CancellationToken ct)
    {
        string path = Generation(revision.Id), stage = path + ".building";
        Native.NewDirectory(stage);
        try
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
            string manifest = Path.Combine(stage, "manifest.bin");
            using (var output = new FileStream(manifest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                output.Write(Magic);
                output.Position = 38;
                using (var compressed = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
                    JsonSerializer.Serialize(compressed, revision);
                output.Position = 38;
                byte[] digest = SHA256.HashData(output);
                output.Position = 6;
                output.Write(digest);
                output.Flush(true);
            }
            File.SetAttributes(manifest, File.GetAttributes(manifest) | FileAttributes.ReadOnly);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, path);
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
