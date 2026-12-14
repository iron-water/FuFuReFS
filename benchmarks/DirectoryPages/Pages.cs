using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

// Matches the public JSONL export, including the physical content locator.
record Row(TreeEntry Entry, GenerationId? Owner, FileAttributes Attributes, EntryPolicy Policy, string? OwnerPath);
record Edge(Row Row, string? Child);
record Root(RevisionInfo Revision, string Page);

static class Codec
{
    static void Optional(BinaryWriter w, string? value)
    {
        w.Write(value != null);
        if (value != null) w.Write(value);
    }
    static string? Optional(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    public static byte[] Encode(Edge[] rows)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.UTF8, true);
        w.Write(rows.Length);
        foreach (var (row, child) in rows)
        {
            var e = row.Entry;
            w.Write(e.RelativePath);
            w.Write((byte)e.Kind);
            w.Write(e.Length);
            w.Write(e.LastWriteUtcTicks);
            w.Write(e.FileId.HasValue);
            if (e.FileId is Guid id) w.Write(id.ToByteArray());
            w.Write(e.Sha256 != null);
            if (e.Sha256 != null) w.Write(Convert.FromHexString(e.Sha256));
            Optional(w, e.LinkTarget);
            w.Write(e.InternalAbsolute);
            w.Write((int?)e.Mode ?? -1);
            w.Write(e.SnapshotOnly);
            Optional(w, row.Owner?.Value);
            w.Write((int)row.Attributes);
            w.Write((int)row.Policy);
            Optional(w, row.OwnerPath);
            w.Write(child != null);
            if (child != null) w.Write(Convert.FromHexString(child));
        }
        return stream.ToArray();
    }

    static UnixFileMode? ReadMode(BinaryReader r)
    {
        int mode = r.ReadInt32();
        return mode < 0 ? null : (UnixFileMode)mode;
    }

    public static Edge[] Decode(byte[] bytes, string digest)
    {
        if (Hash(bytes) != digest) throw new InvalidDataException("Page checksum mismatch");
        using var r = new BinaryReader(new MemoryStream(bytes));
        var rows = new Edge[r.ReadInt32()];
        for (int i = 0; i < rows.Length; i++)
        {
            var e = new TreeEntry(r.ReadString(), (EntryKind)r.ReadByte(), r.ReadInt64(), r.ReadInt64(),
                r.ReadBoolean() ? new Guid(r.ReadBytes(16)) : null,
                r.ReadBoolean() ? Convert.ToHexString(r.ReadBytes(32)) : null, Optional(r), r.ReadBoolean(),
                ReadMode(r)) { SnapshotOnly = r.ReadBoolean() };
            var row = new Row(e, Optional(r) is string key ? new GenerationId(key) : null,
                (FileAttributes)r.ReadInt32(), (EntryPolicy)r.ReadInt32(), Optional(r));
            rows[i] = new(row, r.ReadBoolean() ? Convert.ToHexString(r.ReadBytes(32)) : null);
        }
        if (r.BaseStream.Position != bytes.Length) throw new InvalidDataException("Trailing bytes");
        return rows;
    }
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}

sealed class Pages(string directory, bool mapped = false)
{
    public int Visited { get; private set; }
    public int Written { get; private set; }
    public long WrittenBytes { get; private set; }
    public long ReadBytes { get; private set; }
    public HashSet<string> Seen { get; } = [];

    string Put(Edge[] rows)
    {
        var bytes = Codec.Encode(rows);
        var digest = Codec.Hash(bytes);
        string path = Path.Combine(directory, digest);
        if (File.Exists(path))
        {
            if (!bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path))) throw new InvalidDataException("Damaged page");
            return digest;
        }
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(bytes);
        Written++;
        WrittenBytes += bytes.Length;
        return digest;
    }

    Edge[] Read(string digest)
    {
        Seen.Add(digest);
        var path = Path.Combine(directory, digest);
        byte[] bytes;
        if (mapped)
        {
            using var map = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            using var stream = map.CreateViewStream(0, new FileInfo(path).Length, MemoryMappedFileAccess.Read);
            bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
        }
        else bytes = File.ReadAllBytes(path);
        ReadBytes += bytes.Length;
        return Codec.Decode(bytes, digest);
    }

    public string Import(Row[] rows)
    {
        var groups = rows.ToLookup(x => Path.GetDirectoryName(x.Entry.RelativePath)!);
        return Build("");
        string Build(string parent)
        {
            return Put(groups[parent].Select(row =>
            {
                Visited++;
                var e = row.Entry;
                // Keep the owner's path stable when the namespace prefix changes.
                var local = row with { Entry = e with { RelativePath = Path.GetFileName(e.RelativePath) },
                    OwnerPath = row.Owner == null ? null : row.OwnerPath ?? e.RelativePath };
                return new Edge(local, e.Kind == EntryKind.Directory ? Build(e.RelativePath) : null);
            }).ToArray());
        }
    }

    // Only for a known pure root-child rename under the default policy, with no links.
    public string Rename(string root, string from, string to)
    {
        var edges = Read(root);
        Visited += edges.Length;
        if (edges.Length != 1 || edges[0].Child == null || edges[0].Row.Entry.RelativePath != from)
            throw new InvalidOperationException("Expected the N1 tree");
        var row = edges[0].Row;
        edges[0] = edges[0] with { Row = row with { Entry = row.Entry with { RelativePath = to } } };
        return Put(edges);
    }

    public Row[] Export(string root, string? lookup = null)
    {
        List<Row> rows = [];
        Walk(root, "");
        if (lookup == null) rows.Sort((a, b) => string.CompareOrdinal(a.Entry.RelativePath, b.Entry.RelativePath));
        return rows.ToArray();
        void Walk(string page, string parent)
        {
            foreach (var (row, child) in Read(page))
            {
                Visited++;
                string path = Path.Combine(parent, row.Entry.RelativePath);
                if (lookup == null || lookup == path)
                    rows.Add(row with { Entry = row.Entry with { RelativePath = path }, OwnerPath = row.OwnerPath == path ? null : row.OwnerPath });
                if (child != null && (lookup == null || lookup.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    Walk(child, path);
            }
        }
    }

    public int Sweep(string live)
    {
        Export(live);
        var dead = Directory.GetFiles(directory).Where(p => !Seen.Contains(Path.GetFileName(p))).ToArray();
        foreach (string path in dead) File.Delete(path);
        return dead.Length;
    }
}
