using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

namespace ReadSidecar;

/// <summary>Matches the public SnapshotStore.ExportJsonLines row shape (same record as benchmarks/DirectoryPages).</summary>
sealed record Row(TreeEntry Entry, GenerationId? Owner, FileAttributes Attributes, EntryPolicy Policy, string? OwnerPath);

/// <summary>A disposable index that cannot be trusted. The reader falls back to v2 and discards the file.</summary>
sealed class SidecarRejectedException(string status) : Exception(status)
{
    public string Status { get; } = status;
}

/// <summary>On-disk layout shared by the writer and the reader. All multibyte integers are little endian.</summary>
/// <remarks>
/// file  = [32 byte SHA-256 of rootBody][4 byte rootBody length][rootBody][page payloads]
/// root  = magic(6) version(1) flags(1) platform(1) caseRule(1) storeFormat policyVersion generation
///         chain[id(32 ASCII)+digest(32)] owners[id(32 ASCII)] entryCount pageCount payloadOffset(u64)
///         pages[offset(u64) length(u32) digest(32) parent name]
/// page  = entryCount then entries sorted by name under the platform comparer
/// </remarks>
static class Fmt
{
    public const string Magic = "FFSIDE";
    public const byte Version = 1;
    public const int DigestSize = 32;
    public const int RootPrefix = DigestSize + 4;
    public static readonly byte[] ManifestMagic = "FFGEN\x02"u8.ToArray();
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    public static StringComparer Comparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static byte Platform => OperatingSystem.IsWindows() ? (byte)1 : (byte)0;
    public static byte CaseRule => OperatingSystem.IsWindows() ? (byte)1 : (byte)0;
    public static string StoreFormat => "FuFuReFS.Store/2/" + (OperatingSystem.IsWindows() ? "Windows" : "Unix");

    /// <summary>GenerationId.Key is internal; keep the same shape and reject anything else before using it as a path.</summary>
    public static bool IsGenerationId(string? value) =>
        value is { Length: 32 } && Guid.TryParseExact(value, "N", out var id) && id.ToString("N") == value;

    public static void NoLinks(string path)
    {
        for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new SidecarRejectedException("link_path");
    }

    public static bool ValidName(string name) => name.Length > 0 && name is not ("." or "..") &&
        name.IndexOfAny(InvalidNameChars) < 0 && !(OperatingSystem.IsWindows() && name[^1] is '.' or ' ');

    /// <summary>Same normalization as ReFS.CheckedRelative, used for stored owner paths and link targets.</summary>
    public static bool ValidRelative(string path, out string normalized)
    {
        normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (path.Length == 0) return false;
        foreach (string part in normalized.Split(Path.DirectorySeparatorChar)) if (!ValidName(part)) return false;
        return true;
    }

    public static string CheckedRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !ValidRelative(path, out string normalized) || Path.IsPathFullyQualified(path))
            throw new ArgumentException("Expected a normalized path relative to the tree root.", nameof(path));
        return normalized;
    }

    public static void UInt(Stream s, ulong value)
    {
        while (value >= 0x80) { s.WriteByte((byte)(value | 0x80)); value >>= 7; }
        s.WriteByte((byte)value);
    }

    public static ulong ReadUInt(Stream s)
    {
        ulong result = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift >= 64) throw new SidecarRejectedException("malformed");
            byte b = ReadByte(s);
            result |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return result;
        }
    }

    public static void Int(Stream s, int value) => UInt(s, (ulong)value);

    public static int ReadInt(Stream s)
    {
        ulong value = ReadUInt(s);
        if (value > int.MaxValue) throw new SidecarRejectedException("malformed");
        return (int)value;
    }

    public static void Str(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        UInt(s, (ulong)bytes.Length);
        s.Write(bytes);
    }

    public static string ReadStr(Stream s)
    {
        ulong length = ReadUInt(s);
        if (length > 1 << 20) throw new SidecarRejectedException("malformed");
        byte[] bytes = new byte[(int)length];
        s.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    public static byte ReadByte(Stream s)
    {
        int value = s.ReadByte();
        if (value < 0) throw new SidecarRejectedException("truncated");
        return (byte)value;
    }

    public static byte Flag(Stream s)
    {
        byte value = ReadByte(s);
        if (value > 1) throw new SidecarRejectedException("malformed");
        return value;
    }

    public static void FixedU64(Stream s, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        s.Write(bytes);
    }

    public static long ReadFixedU64(Stream s)
    {
        Span<byte> bytes = stackalloc byte[8];
        s.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt64LittleEndian(bytes);
    }

    public static void FixedU32(Stream s, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        s.Write(bytes);
    }

    public static int ReadFixedU32(Stream s)
    {
        Span<byte> bytes = stackalloc byte[4];
        s.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }
}

sealed record PageInfo(long Offset, int Length, string Parent, string Name, byte[] Digest);

/// <summary>Read-only view of one generation. Pages are verified on every access; nothing is trusted across calls.</summary>
sealed class SidecarIndex : IDisposable
{
    private readonly FileStream file;
    private readonly PageInfo[] pages;
    private readonly string[] owners;
    private readonly Dictionary<PageInfo, Row[]> cache = [];
    private long bytesRead;
    private int pagesRead;

    public string FilePath { get; }
    public string Generation { get; }
    public string PolicyVersion { get; }
    public string StoreFormat { get; }
    public int EntryCount { get; }
    public long RootBytes { get; }
    public long FileBytes { get; }
    public IReadOnlyList<string> Chain { get; }
    public bool CachePages { get; set; }
    public long BytesRead => bytesRead;
    public int PagesRead => pagesRead;

    private SidecarIndex(FileStream file, string filePath, string generation, string policyVersion, string storeFormat,
        string[] chain, string[] owners, int entryCount, long rootBytes, long fileBytes, PageInfo[] pages)
    {
        this.file = file;
        this.pages = pages;
        this.owners = owners;
        FilePath = filePath;
        Generation = generation;
        PolicyVersion = policyVersion;
        StoreFormat = storeFormat;
        Chain = chain;
        EntryCount = entryCount;
        RootBytes = rootBytes;
        FileBytes = fileBytes;
        bytesRead = rootBytes;
    }

    /// <summary>Opens and fully binds the index to the store: format, platform, case rule, policy, generation, chain.</summary>
    public static SidecarIndex? TryOpen(string storeRoot, string sidecarDir, GenerationId generation, string policyVersion, out string status)
    {
        status = "ok";
        if (!Fmt.IsGenerationId(generation.Value)) { status = "generation_format"; return null; }
        string path = Path.Combine(sidecarDir, generation.Value + ".idx");
        FileStream? file = null;
        try
        {
            if (!File.Exists(path)) { status = "missing"; return null; }
            Fmt.NoLinks(path);
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.RandomAccess);
            long fileBytes = file.Length;
            if (fileBytes < Fmt.RootPrefix) throw new SidecarRejectedException("truncated");
            byte[] prefix = new byte[Fmt.RootPrefix];
            file.ReadExactly(prefix);
            int rootLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(Fmt.DigestSize, 4));
            if (rootLength <= 0 || fileBytes < Fmt.RootPrefix + rootLength) throw new SidecarRejectedException("truncated");
            byte[] body = new byte[rootLength];
            file.ReadExactly(body);
            if (!SHA256.HashData(body).AsSpan().SequenceEqual(prefix.AsSpan(0, Fmt.DigestSize)))
                throw new SidecarRejectedException("root_digest");
            var parsed = ParseBody(body, storeRoot, generation.Value, policyVersion, fileBytes);
            var index = new SidecarIndex(file, path, generation.Value, policyVersion, parsed.StoreFormat, parsed.Chain,
                parsed.Owners, parsed.EntryCount, Fmt.RootPrefix + rootLength, fileBytes, parsed.Pages);
            file = null;
            return index;
        }
        catch (SidecarRejectedException error) { status = error.Status; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { status = "io"; }
        finally { file?.Dispose(); }
        return null;
    }

    private sealed record ParsedRoot(string StoreFormat, string[] Chain, string[] Owners, int EntryCount, PageInfo[] Pages);

    private static ParsedRoot ParseBody(byte[] body, string storeRoot, string generation, string policyVersion, long fileBytes)
    {
        using var s = new MemoryStream(body, false);
        byte[] magic = new byte[Fmt.Magic.Length];
        s.ReadExactly(magic);
        if (!magic.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(Fmt.Magic)) || Fmt.ReadByte(s) != Fmt.Version || Fmt.ReadByte(s) != 0)
            throw new SidecarRejectedException("format");
        if (Fmt.ReadByte(s) != Fmt.Platform) throw new SidecarRejectedException("platform");
        if (Fmt.ReadByte(s) != Fmt.CaseRule) throw new SidecarRejectedException("case_rule");
        string storeFormat = Fmt.ReadStr(s);
        string actual = StoreSidecar.ReadStoreFormat(storeRoot);
        if (actual != Fmt.StoreFormat || storeFormat != actual) throw new SidecarRejectedException("store_format");
        if (Fmt.ReadStr(s) != policyVersion) throw new SidecarRejectedException("policy_version");
        if (Fmt.ReadStr(s) != generation) throw new SidecarRejectedException("generation");
        int chainCount = Fmt.ReadInt(s);
        if (chainCount <= 0 || chainCount > 4096) throw new SidecarRejectedException("malformed");
        string[] chain = new string[chainCount];
        byte[][] digests = new byte[chainCount][];
        for (int i = 0; i < chainCount; i++)
        {
            chain[i] = Fmt.ReadStr(s);
            if (!Fmt.IsGenerationId(chain[i])) throw new SidecarRejectedException("malformed");
            digests[i] = new byte[Fmt.DigestSize];
            s.ReadExactly(digests[i]);
        }
        if (chain[0] != generation || chain.Distinct(StringComparer.Ordinal).Count() != chainCount)
            throw new SidecarRejectedException("chain_malformed");
        int ownerCount = Fmt.ReadInt(s);
        if (ownerCount < 0 || ownerCount > 1 << 16) throw new SidecarRejectedException("malformed");
        string[] owners = new string[ownerCount];
        for (int i = 0; i < ownerCount; i++)
        {
            owners[i] = Fmt.ReadStr(s);
            if (!Fmt.IsGenerationId(owners[i])) throw new SidecarRejectedException("malformed");
        }
        int entryCount = Fmt.ReadInt(s);
        int pageCount = Fmt.ReadInt(s);
        long payloadOffset = Fmt.ReadFixedU64(s);
        if (entryCount < 0 || pageCount < 0 || pageCount > 1 << 20) throw new SidecarRejectedException("malformed");
        var pages = new PageInfo[pageCount];
        for (int i = 0; i < pageCount; i++)
        {
            long offset = Fmt.ReadFixedU64(s);
            int length = Fmt.ReadFixedU32(s);
            byte[] digest = new byte[Fmt.DigestSize];
            s.ReadExactly(digest);
            string parent = Fmt.ReadStr(s);
            string name = Fmt.ReadStr(s);
            if (parent.Length > 0 && (!Fmt.ValidRelative(parent, out string norm) || norm != parent))
                throw new SidecarRejectedException("malformed");
            if (!Fmt.ValidName(name)) throw new SidecarRejectedException("malformed");
            if (offset < payloadOffset || length <= 0 || offset > fileBytes - length)
                throw new SidecarRejectedException("truncated");
            if (i > 0 && Compare(pages[i - 1].Parent, pages[i - 1].Name, parent, name) >= 0)
                throw new SidecarRejectedException("malformed");
            pages[i] = new PageInfo(offset, length, parent, name, digest);
        }
        if (s.Position != body.Length || payloadOffset != Fmt.RootPrefix + body.Length)
            throw new SidecarRejectedException("malformed");
        if (File.Exists(Path.Combine(storeRoot, "generations", generation, "data.reclaimed")))
            throw new SidecarRejectedException("reclaimed");
        VerifyChain(storeRoot, chain, digests);
        return new(storeFormat, chain, owners, entryCount, pages);
    }

    /// <summary>Every manifest in the storage chain must still hash to the bound digest.</summary>
    private static void VerifyChain(string storeRoot, string[] chain, byte[][] digests)
    {
        for (int i = 0; i < chain.Length; i++)
        {
            string manifest = Path.Combine(storeRoot, "generations", chain[i], "manifest.bin");
            if (!File.Exists(manifest)) throw new SidecarRejectedException("chain_missing");
            Fmt.NoLinks(manifest);
            using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
            byte[] header = new byte[6];
            try { stream.ReadExactly(header); }
            catch (EndOfStreamException) { throw new SidecarRejectedException("chain_header"); }
            if (!header.AsSpan().SequenceEqual(Fmt.ManifestMagic)) throw new SidecarRejectedException("chain_header");
            if (!SHA256.HashData(stream).AsSpan().SequenceEqual(digests[i])) throw new SidecarRejectedException("chain_mismatch");
        }
    }

    private static int Compare(string leftParent, string leftName, string rightParent, string rightName)
    {
        int order = Fmt.Comparer.Compare(leftParent, rightParent);
        return order != 0 ? order : Fmt.Comparer.Compare(leftName, rightName);
    }

    public Row? Find(string relativePath)
    {
        string path = Fmt.CheckedRelative(relativePath);
        return FindIn(Path.GetDirectoryName(path)!, Path.GetFileName(path));
    }

    /// <summary>Same lookup, but every ancestor directory entry must exist in the index before the entry is returned.</summary>
    public Row? FindVerified(string relativePath)
    {
        string path = Fmt.CheckedRelative(relativePath);
        string[] parts = path.Split(Path.DirectorySeparatorChar);
        string parent = "";
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var ancestor = FindIn(parent, parts[i]);
            if (ancestor == null) return null;
            if (ancestor.Entry.Kind != EntryKind.Directory) throw new SidecarRejectedException("not_directory");
            parent = parent.Length == 0 ? parts[i] : parent + Path.DirectorySeparatorChar + parts[i];
        }
        return FindIn(parent, parts[^1]);
    }

    private Row? FindIn(string parent, string name)
    {
        int low = 0, high = pages.Length - 1, found = -1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (Compare(pages[mid].Parent, pages[mid].Name, parent, name) <= 0) { found = mid; low = mid + 1; }
            else high = mid - 1;
        }
        if (found < 0 || !Fmt.Comparer.Equals(pages[found].Parent, parent)) return null;
        foreach (var row in ReadPage(pages[found]))
            if (Fmt.Comparer.Equals(Path.GetFileName(row.Entry.RelativePath), name)) return row;
        return null;
    }

    /// <summary>All direct children of one directory. Pages never span parents.</summary>
    public Row[] List(string relativeDirectory)
    {
        string parent = relativeDirectory.Length == 0 ? "" : Fmt.CheckedRelative(relativeDirectory);
        int low = 0, high = pages.Length;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (Fmt.Comparer.Compare(pages[mid].Parent, parent) < 0) low = mid + 1; else high = mid;
        }
        var rows = new List<Row>();
        for (int i = low; i < pages.Length && Fmt.Comparer.Equals(pages[i].Parent, parent); i++)
            rows.AddRange(ReadPage(pages[i]));
        return [.. rows];
    }

    /// <summary>Reads and checks every page, then validates the namespace shape of the whole index.</summary>
    public Row[] Scan()
    {
        var rows = new List<Row>(EntryCount);
        foreach (var page in pages) rows.AddRange(ReadPage(page));
        if (rows.Count != EntryCount) throw new SidecarRejectedException("entry_count");
        var index = new Dictionary<string, Row>(rows.Count, Fmt.Comparer);
        foreach (var row in rows)
            if (!index.TryAdd(row.Entry.RelativePath, row)) throw new SidecarRejectedException("duplicate");
        foreach (var row in rows)
        {
            var entry = row.Entry;
            string parent = Path.GetDirectoryName(entry.RelativePath)!;
            if (parent.Length > 0 && (!index.TryGetValue(parent, out var directory) || directory.Entry.Kind != EntryKind.Directory))
                throw new SidecarRejectedException("missing_parent");
            if (entry.Kind == EntryKind.File && entry.Sha256 == null) throw new SidecarRejectedException("malformed");
            if (entry.Kind is EntryKind.FileLink or EntryKind.DirectoryLink or EntryKind.Junction && string.IsNullOrEmpty(entry.LinkTarget))
                throw new SidecarRejectedException("malformed");
        }
        return [.. rows];
    }

    private Row[] ReadPage(PageInfo page)
    {
        if (CachePages && cache.TryGetValue(page, out var cached)) return cached;
        byte[] bytes = new byte[page.Length];
        file.Position = page.Offset;
        file.ReadExactly(bytes);
        bytesRead += bytes.Length;
        pagesRead++;
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(page.Digest)) throw new SidecarRejectedException("page_digest");
        var rows = DecodePage(bytes, page.Parent, owners);
        if (CachePages) cache[page] = rows;
        return rows;
    }

    private static Row[] DecodePage(byte[] bytes, string parent, string[] owners)
    {
        using var s = new MemoryStream(bytes, false);
        int count = Fmt.ReadInt(s);
        var rows = new Row[count];
        string? previous = null;
        for (int i = 0; i < count; i++)
        {
            string name = Fmt.ReadStr(s);
            if (!Fmt.ValidName(name) || (previous != null && Fmt.Comparer.Compare(previous, name) >= 0))
                throw new SidecarRejectedException("malformed");
            previous = name;
            int kindValue = Fmt.ReadInt(s);
            if (kindValue < 0 || kindValue > (int)EntryKind.Junction) throw new SidecarRejectedException("malformed");
            var kind = (EntryKind)kindValue;
            ulong length = Fmt.ReadUInt(s);
            ulong ticks = Fmt.ReadUInt(s);
            if (length > long.MaxValue || ticks > (ulong)DateTime.MaxValue.Ticks) throw new SidecarRejectedException("malformed");
            string? sha = Fmt.Flag(s) == 1 ? Convert.ToHexString(ReadDigest(s)) : null;
            string? link = Fmt.Flag(s) == 1 ? Fmt.ReadStr(s) : null;
            bool internalAbsolute = Fmt.Flag(s) == 1;
            UnixFileMode? mode = Fmt.Flag(s) == 1 ? (UnixFileMode)Fmt.ReadInt(s) : null;
            bool snapshotOnly = Fmt.Flag(s) == 1;
            int owner = Fmt.ReadInt(s);
            if (owner < 0 || owner > owners.Length) throw new SidecarRejectedException("malformed");
            string? ownerPath = Fmt.Flag(s) == 1 ? Fmt.ReadStr(s) : null;
            ulong attributes = Fmt.ReadUInt(s);
            if (attributes > uint.MaxValue) throw new SidecarRejectedException("malformed");
            int policyValue = Fmt.ReadInt(s);
            if (!Enum.IsDefined((EntryPolicy)policyValue)) throw new SidecarRejectedException("malformed");
            if (kind == EntryKind.File && sha == null) throw new SidecarRejectedException("malformed");
            if (kind is EntryKind.FileLink or EntryKind.DirectoryLink or EntryKind.Junction && string.IsNullOrEmpty(link))
                throw new SidecarRejectedException("malformed");
            if (internalAbsolute && link != "." && (link == null || !Fmt.ValidRelative(link, out _)))
                throw new SidecarRejectedException("malformed");
            if (ownerPath != null && (!Fmt.ValidRelative(ownerPath, out string normalizedOwner) || normalizedOwner != ownerPath))
                throw new SidecarRejectedException("malformed");
            string relative = parent.Length == 0 ? name : parent + Path.DirectorySeparatorChar + name;
            var entry = new TreeEntry(relative, kind, (long)length, (long)ticks, null, sha, link, internalAbsolute, mode)
            { SnapshotOnly = snapshotOnly };
            rows[i] = new(entry, owner == 0 ? null : new GenerationId(owners[owner - 1]),
                (FileAttributes)(uint)attributes, (EntryPolicy)policyValue, ownerPath);
        }
        if (s.Position != bytes.Length) throw new SidecarRejectedException("malformed");
        return rows;
    }

    private static byte[] ReadDigest(Stream s)
    {
        byte[] digest = new byte[Fmt.DigestSize];
        s.ReadExactly(digest);
        return digest;
    }

    public void Dispose() => file.Dispose();
}

sealed record Forge(string? PolicyVersion = null, byte? CaseRule = null, byte? Platform = null, string? StoreFormat = null,
    string? Generation = null, Func<Row, Row>? Alter = null, Func<Row, bool>? Omit = null);

sealed record SidecarBuild(string Path, long Bytes, long RootBytes, int Pages, int Entries, double EncodeMs, double WriteMs);

/// <summary>Writes a sidecar from rows that v2 already validated. The temp file is renamed atomically.</summary>
static class SidecarBuilder
{
    public static SidecarBuild Build(string sidecarDir, string storeFormat, string policyVersion, GenerationId generation,
        (string Id, byte[] Digest)[] chain, Row[] rows, Forge? forge = null)
    {
        forge ??= new();
        var timer = Stopwatch.StartNew();
        if (forge.Omit != null) rows = [.. rows.Where(row => !forge.Omit(row))];
        if (forge.Alter != null) rows = [.. rows.Select(forge.Alter)];
        string generationText = forge.Generation ?? generation.Value;
        string policy = forge.PolicyVersion ?? policyVersion;
        string format = forge.StoreFormat ?? storeFormat;
        byte platform = forge.Platform ?? Fmt.Platform;
        byte caseRule = forge.CaseRule ?? Fmt.CaseRule;

        var owners = new List<string>();
        var ownerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.Owner is { } owner)
            {
                if (!Fmt.IsGenerationId(owner.Value)) throw new InvalidDataException("Invalid owner generation.");
                if (!ownerIndex.ContainsKey(owner.Value)) { owners.Add(owner.Value); ownerIndex[owner.Value] = owners.Count; }
            }
        var groups = rows.GroupBy(row => Path.GetDirectoryName(row.Entry.RelativePath)!)
            .Select(g => (Parent: g.Key, Rows: g.OrderBy(row => Path.GetFileName(row.Entry.RelativePath), Fmt.Comparer).ToList()))
            .OrderBy(g => g.Parent, Fmt.Comparer)
            .ToList();
        var payloads = new List<(string Parent, string First, byte[] Bytes)>(groups.Count);
        foreach (var (parent, group) in groups)
        {
            if (parent.Length > 0 && (!Fmt.ValidRelative(parent, out string normalized) || normalized != parent))
                throw new InvalidDataException("Invalid parent directory: " + parent);
            string? previous = null;
            foreach (var row in group)
            {
                string name = Path.GetFileName(row.Entry.RelativePath);
                if (!Fmt.ValidName(name) || (previous != null && Fmt.Comparer.Compare(previous, name) >= 0) ||
                    (parent.Length == 0 ? name : parent + Path.DirectorySeparatorChar + name) != row.Entry.RelativePath)
                    throw new InvalidDataException("Invalid or unordered entry: " + row.Entry.RelativePath);
                previous = name;
            }
            payloads.Add((parent, Path.GetFileName(group[0].Entry.RelativePath), EncodePage(group, ownerIndex)));
        }
        byte[] body = BuildRoot(format, policy, generationText, platform, caseRule, chain, owners, rows.Length, payloads, new long[payloads.Count], 0);
        long payloadOffset = Fmt.RootPrefix + body.Length;
        var offsets = new long[payloads.Count];
        long end = payloadOffset;
        for (int i = 0; i < payloads.Count; i++) { offsets[i] = end; end += payloads[i].Bytes.Length; }
        body = BuildRoot(format, policy, generationText, platform, caseRule, chain, owners, rows.Length, payloads, offsets, payloadOffset);
        byte[] digest = SHA256.HashData(body);
        double encodeMs = timer.Elapsed.TotalMilliseconds;

        Directory.CreateDirectory(sidecarDir);
        string path = System.IO.Path.Combine(sidecarDir, generation.Value + ".idx");
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                stream.Write(digest);
                Fmt.FixedU32(stream, body.Length);
                stream.Write(body);
                foreach (var page in payloads) stream.Write(page.Bytes);
                stream.Flush(true);
            }
            Fmt.NoLinks(sidecarDir);
            if (File.Exists(path)) Fmt.NoLinks(path);
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        double writeMs = timer.Elapsed.TotalMilliseconds - encodeMs;
        return new(path, end, Fmt.RootPrefix + body.Length, payloads.Count, rows.Length, encodeMs, writeMs);
    }

    private static byte[] EncodePage(List<Row> group, Dictionary<string, int> owners)
    {
        using var s = new MemoryStream();
        Fmt.Int(s, group.Count);
        foreach (var row in group)
        {
            var entry = row.Entry;
            Fmt.Str(s, Path.GetFileName(entry.RelativePath));
            Fmt.Int(s, (int)entry.Kind);
            Fmt.UInt(s, (ulong)entry.Length);
            Fmt.UInt(s, (ulong)entry.LastWriteUtcTicks);
            if (entry.Sha256 is { } sha) { Fmt.Int(s, 1); s.Write(Convert.FromHexString(sha)); } else Fmt.Int(s, 0);
            if (entry.LinkTarget is { } link) { Fmt.Int(s, 1); Fmt.Str(s, link); } else Fmt.Int(s, 0);
            Fmt.Int(s, entry.InternalAbsolute ? 1 : 0);
            if (entry.Mode is { } mode) { Fmt.Int(s, 1); Fmt.Int(s, (int)mode); } else Fmt.Int(s, 0);
            Fmt.Int(s, entry.SnapshotOnly ? 1 : 0);
            Fmt.Int(s, row.Owner is { } owner ? owners[owner.Value] : 0);
            if (row.OwnerPath is { } ownerPath) { Fmt.Int(s, 1); Fmt.Str(s, ownerPath); } else Fmt.Int(s, 0);
            Fmt.UInt(s, (uint)row.Attributes);
            Fmt.Int(s, (int)row.Policy);
        }
        return s.ToArray();
    }

    private static byte[] BuildRoot(string storeFormat, string policyVersion, string generation, byte platform, byte caseRule,
        (string Id, byte[] Digest)[] chain, List<string> owners, int entries,
        List<(string Parent, string First, byte[] Bytes)> payloads, long[] offsets, long payloadOffset)
    {
        using var s = new MemoryStream();
        s.Write(Encoding.ASCII.GetBytes(Fmt.Magic));
        s.WriteByte(Fmt.Version);
        s.WriteByte(0);
        s.WriteByte(platform);
        s.WriteByte(caseRule);
        Fmt.Str(s, storeFormat);
        Fmt.Str(s, policyVersion);
        Fmt.Str(s, generation);
        Fmt.Int(s, chain.Length);
        foreach (var (id, digest) in chain) { Fmt.Str(s, id); s.Write(digest); }
        Fmt.Int(s, owners.Count);
        foreach (string owner in owners) Fmt.Str(s, owner);
        Fmt.Int(s, entries);
        Fmt.Int(s, payloads.Count);
        Fmt.FixedU64(s, payloadOffset);
        for (int i = 0; i < payloads.Count; i++)
        {
            Fmt.FixedU64(s, offsets[i]);
            Fmt.FixedU32(s, payloads[i].Bytes.Length);
            s.Write(SHA256.HashData(payloads[i].Bytes));
            Fmt.Str(s, payloads[i].Parent);
            Fmt.Str(s, payloads[i].First);
        }
        return s.ToArray();
    }
}

/// <summary>Bridge between the v2 store's public read APIs and the sidecar format.</summary>
static class StoreSidecar
{
    /// <summary>Storage chain with the same (id, SHA-256) proof the store keeps for its own read cache.</summary>
    public static (string Id, byte[] Digest)[] Chain(SnapshotStore store, GenerationId id)
    {
        var chain = new List<(string, byte[])>();
        var info = store.GetRevision(id);
        while (true)
        {
            chain.Add((info.Id.Value, ManifestDigest(store.Root, info.Id)));
            if (info.StorageParent is not { } parent) break;
            var next = store.GetRevision(parent);
            if (next.Depth != info.Depth - 1) throw new InvalidDataException("Broken generation chain.");
            info = next;
        }
        return [.. chain];
    }

    public static byte[] ManifestDigest(string storeRoot, GenerationId id)
    {
        string manifest = Path.Combine(storeRoot, "generations", id.Value, "manifest.bin");
        Fmt.NoLinks(manifest);
        using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
        byte[] header = new byte[6];
        stream.ReadExactly(header);
        if (!header.AsSpan().SequenceEqual(Fmt.ManifestMagic)) throw new InvalidDataException("Invalid checkpoint manifest header.");
        return SHA256.HashData(stream);
    }

    public static string ReadStoreFormat(string storeRoot)
    {
        string marker = Path.Combine(storeRoot, "format");
        Fmt.NoLinks(marker);
        // Write(marker, format) stores a JSON string; the format itself never needs escapes.
        string text = File.ReadAllText(marker);
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1];
        return text.Length > 0 ? text : throw new SidecarRejectedException("store_format");
    }

    public static byte[] ExportJsonLines(SnapshotStore store, GenerationId id)
    {
        using var buffer = new MemoryStream();
        store.ExportJsonLines(id, buffer);
        return buffer.ToArray();
    }

    public static Row[] ParseRows(byte[] jsonl)
    {
        var rows = new List<Row>();
        foreach (string line in Encoding.UTF8.GetString(jsonl).Split('\n'))
            if (line.Length > 0) rows.Add(JsonSerializer.Deserialize<Row>(line) ?? throw new InvalidDataException("Invalid export row."));
        return [.. rows];
    }

    public static Row[] Rows(SnapshotStore store, GenerationId id) => ParseRows(ExportJsonLines(store, id));

    /// <summary>Physical content file for a row, exactly as the store resolves it.</summary>
    public static string SourcePath(string storeRoot, Row row)
    {
        if (row.Owner is not { } owner || !Fmt.IsGenerationId(owner.Value)) throw new InvalidDataException("Entry has no owner: " + row.Entry.RelativePath);
        string relative = row.OwnerPath ?? row.Entry.RelativePath;
        if (!Fmt.ValidRelative(relative, out string normalized) || normalized != relative) throw new InvalidDataException("Invalid owner path.");
        return Path.Combine(storeRoot, "generations", owner.Value, "files", normalized);
    }
}
