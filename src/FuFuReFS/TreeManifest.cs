using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuReFS;

public enum EntryKind { File, Directory, FileLink, DirectoryLink, Junction }

/// <summary>FileId identifies a live Windows entry, not its content. Internal absolute links store a root-relative target.</summary>
public sealed record TreeEntry(string RelativePath, EntryKind Kind, long Length = 0, long LastWriteUtcTicks = 0,
    Guid? FileId = null, string? Sha256 = null, string? LinkTarget = null, bool InternalAbsolute = false, UnixFileMode? Mode = null)
{
    // Keep the original constructor, deconstructor and canonical JSON when the mark is absent.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SnapshotOnly { get; init; }
}

/// <summary>A missing Before means added. A missing After means deleted.</summary>
public sealed record TreeChange(string RelativePath, TreeEntry? Before, TreeEntry? After);

public sealed class TreeManifest
{
    private sealed record Document(int Version, bool Windows, bool HashContents, TreeEntry[] Entries);
    private readonly Document document;
    private readonly Dictionary<string, Dictionary<string, TreeEntry>> children = new(ReFS.PathComparer);
    private readonly Lazy<Dictionary<string, byte[]>> hashes;
    public IReadOnlyList<TreeEntry> Entries { get; }
    public bool HashContents => document.HashContents;
    public long FileCount { get; }
    public long DirectoryCount { get; }
    public long LinkCount { get; }
    public long LogicalBytes { get; }

    /// <summary>Looks up a relative path in the immutable namespace without resolving symlinks.</summary>
    public TreeEntry? GetEntry(string relativePath)
    {
        string path = ReFS.CheckedRelative(relativePath);
        return children.GetValueOrDefault(Path.GetDirectoryName(path)!)?.GetValueOrDefault(path);
    }

    /// <summary>Entries directly below one normalized relative directory, keyed by full relative path; null when absent.</summary>
    internal IReadOnlyDictionary<string, TreeEntry>? ChildrenOf(string relativeDirectory) =>
        relativeDirectory.Length == 0 ? children[""] : children.GetValueOrDefault(relativeDirectory);

    internal IReadOnlyList<TreeEntry> SelectEntries(CloneOptions options)
    {
        if (!options.Filtered) return Entries;
        var selection = new PathSelection(options.Include, options.Exclude);
        var pending = new Stack<string>();
        pending.Push("");
        var selected = new List<TreeEntry>();
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in children[directory].Values)
            {
                bool dir = entry.Kind == EntryKind.Directory;
                if (!selection.Allows(entry.RelativePath, dir)) continue;
                selected.Add(entry);
                if (dir) pending.Push(entry.RelativePath);
            }
        }
        return selected;
    }
    public string RootHash => Convert.ToHexString(hashes.Value[""]);
    internal Dictionary<string, byte[]> DirectoryHashes => hashes.Value;

    internal static byte[] HashDirectory(IEnumerable<TreeEntry> ordinalSortedChildren, Func<string, byte[]> childDirHash)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var encoded = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(encoded);
        foreach (var item in ordinalSortedChildren)
        {
            encoded.ResetWrittenCount();
            writer.Reset(encoded);
            JsonSerializer.Serialize(writer, item.FileId == null ? item : item with { FileId = null });
            writer.Flush();
            h.AppendData(encoded.WrittenSpan);
            if (item.Kind == EntryKind.Directory) h.AppendData(childDirHash(item.RelativePath));
        }
        return h.GetHashAndReset();
    }

    internal TreeManifest(TreeEntry[] entries, bool hashContents) : this(entries, hashContents, deferTreeHash: false) { }

    internal TreeManifest(TreeEntry[] entries, bool hashContents, bool deferTreeHash)
    {
        document = new(1, OperatingSystem.IsWindows(), hashContents, entries);
        // Canonical manifests and freshly replayed full roots already have ordinal path order.
        // Deltas and live walks can be unsorted. Keep the same sort and validation for those inputs.
        for (int i = 1; i < entries.Length; i++)
        {
            if (string.CompareOrdinal(entries[i - 1].RelativePath, entries[i].RelativePath) <= 0) continue;
            Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
            break;
        }
        Entries = Array.AsReadOnly(entries);
        children.Add("", new(ReFS.PathComparer));
        foreach (var e in entries)
        {
            var path = ReFS.CheckedRelative(e.RelativePath);
            string parent = Path.GetDirectoryName(path)!;
            if (path != e.RelativePath || !children.TryGetValue(parent, out var siblings) || !siblings.TryAdd(path, e))
                throw new InvalidDataException("Invalid or duplicate entry: " + path);
            ValidateMetadata(e, hashContents);
            if (e.Kind == EntryKind.Directory)
            {
                DirectoryCount++;
                children.Add(path, new(ReFS.PathComparer));
            }
            else if (e.Kind == EntryKind.File) { FileCount++; LogicalBytes = checked(LogicalBytes + e.Length); }
            else LinkCount++;
        }
        // Store reads require all validation above, but only comparisons and RootHash consume directory digests.
        hashes = new(BuildHashes);
        if (!deferTreeHash) _ = hashes.Value;
    }

    // A paged reader validates the same metadata without constructing the rest of the tree.
    internal static void ValidateMetadata(TreeEntry e, bool hashContents)
    {
        if (!Enum.IsDefined(e.Kind) || e.Length < 0 || e.LastWriteUtcTicks < 0 || e.LastWriteUtcTicks > DateTime.MaxValue.Ticks)
            throw new InvalidDataException("Invalid entry: " + e.RelativePath);
        if (e.Kind == EntryKind.File && hashContents && !ReFS.IsDigest(e.Sha256))
            throw new InvalidDataException("Missing content hash: " + e.RelativePath);
        if (e.Kind is EntryKind.FileLink or EntryKind.DirectoryLink or EntryKind.Junction)
        {
            if (string.IsNullOrEmpty(e.LinkTarget)) throw new InvalidDataException("Missing link target: " + e.RelativePath);
            if (e.InternalAbsolute && e.LinkTarget != ".") ReFS.CheckedRelative(e.LinkTarget);
        }
    }

    private Dictionary<string, byte[]> BuildHashes()
    {
        var result = new Dictionary<string, byte[]>(children.Count, ReFS.PathComparer);
        // A parent sorts before its children. Hash bottom-up, excluding volume-specific file identities.
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var encoded = new ArrayBufferWriter<byte>(512);
        using var writer = new Utf8JsonWriter(encoded);
        foreach (string dir in children.Keys.OrderDescending(StringComparer.Ordinal))
        {
            foreach (var item in children[dir].Values)
            {
                // Keep v1 canonical JSON and object IDs while reusing the writer and backing array.
                encoded.ResetWrittenCount();
                writer.Reset(encoded);
                JsonSerializer.Serialize(writer, item.FileId == null ? item : item with { FileId = null });
                writer.Flush();
                h.AppendData(encoded.WrittenSpan);
                if (item.Kind == EntryKind.Directory) h.AppendData(result[item.RelativePath]);
            }
            result.Add(dir, h.GetHashAndReset());
        }
        return result;
    }

    public void Save(Stream output) => JsonSerializer.Serialize(output, document);

    public static TreeManifest Load(Stream input)
    {
        var doc = JsonSerializer.Deserialize<Document>(input);
        if (doc is not { Version: 1, Entries: not null } || doc.Windows != OperatingSystem.IsWindows() || doc.Entries.Any(e => e == null))
            throw new InvalidDataException("Unsupported tree manifest format or platform.");
        return new(doc.Entries, doc.HashContents);
    }

    public IReadOnlyList<TreeChange> CompareDirectory(string path, CancellationToken cancellationToken = default) =>
        Compare(ReFS.CaptureManifest(path, HashContents, cancellationToken));

    public IReadOnlyList<TreeChange> Compare(TreeManifest other) => Compare(other, includeSnapshotOnly: false);

    public IReadOnlyList<TreeChange> Compare(TreeManifest other, bool includeSnapshotOnly)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (HashContents != other.HashContents) throw new ArgumentException("Manifest hash modes must match.", nameof(other));
        var leftHashes = hashes.Value;
        var rightHashes = other.hashes.Value;
        var changed = new List<TreeChange>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out var dir))
        {
            if (leftHashes.TryGetValue(dir, out var a) && rightHashes.TryGetValue(dir, out var b) && a.AsSpan().SequenceEqual(b)) continue;
            children.TryGetValue(dir, out var left);
            other.children.TryGetValue(dir, out var right);
            IEnumerable<string> names = left?.Keys.AsEnumerable() ?? [];
            if (right != null) names = names.Union(right.Keys, ReFS.PathComparer);
            foreach (var name in names)
            {
                var before = left?.GetValueOrDefault(name);
                var after = right?.GetValueOrDefault(name);
                if (!includeSnapshotOnly && (before?.SnapshotOnly == true || after?.SnapshotOnly == true)) continue;
                if (before == null || after == null || before with { FileId = null } != after with { FileId = null })
                    changed.Add(new(name, before, after));
                if (before?.Kind == EntryKind.Directory || after?.Kind == EntryKind.Directory) pending.Push(name);
            }
        }
        changed.Sort((x, y) => StringComparer.Ordinal.Compare(x.RelativePath, y.RelativePath));
        return changed;
    }
}

public static partial class ReFS
{
    internal static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static string HashFile(string path, CancellationToken ct) => HashFile(path, ct, out _);

    internal static string HashFile(string path, CancellationToken ct, out long bytesRead)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return HashFile(file, ct, out bytesRead);
    }

    internal static string HashFile(FileStream file, CancellationToken ct, out long bytesRead, int bufferBytes = 128 * 1024, bool readAhead = true)
    {
        bytesRead = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        ct.ThrowIfCancellationRequested();
        // Overlap one sequential read-ahead buffer with SHA-256 on large files (>= 8 MiB) when not already
        // overlapped by an outer parallel pipeline (such as TryPrepare).
        // Strict byte order is preserved; the single background read always drains before returning buffers.
        if (readAhead && bufferBytes >= 512 * 1024 && file.CanSeek && file.Length - file.Position >= 8L * 1024 * 1024)
        {
            var current = ArrayPool<byte>.Shared.Rent(bufferBytes);
            var next = ArrayPool<byte>.Shared.Rent(bufferBytes);
            Task<int>? pending = null;
            try
            {
                int n = file.Read(current, 0, bufferBytes);
                while (n > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var readTarget = next;
                    pending = Task.Run(() => file.Read(readTarget, 0, bufferBytes));
                    hash.AppendData(current, 0, n);
                    bytesRead += n;
                    n = pending.GetAwaiter().GetResult();
                    pending = null;
                    (current, next) = (next, current);
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            finally
            {
                if (pending != null)
                {
                    try { pending.GetAwaiter().GetResult(); }
                    catch { }
                }
                ArrayPool<byte>.Shared.Return(current);
                ArrayPool<byte>.Shared.Return(next);
            }
        }
        var buffer = ArrayPool<byte>.Shared.Rent(bufferBytes);
        try
        {
            int n;
            while ((n = file.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, n);
                bytesRead += n;
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>Captures a stable tree without following links. Content hashing reads all regular file data.</summary>
    public static TreeManifest CaptureManifest(string directory, bool hashContents = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string root = Full(directory);
        NoLinks(root);
        var result = new List<TreeEntry>();
        var stack = new Stack<string>();
        stack.Push("");
        while (stack.TryPop(out var dir))
        {
            DirectoryIdentities.Visit(Path.Combine(root, dir), item =>
            {
                string relative = Path.Combine(dir, item.Name);
                if (item.Link)
                {
                    string path = Path.Combine(root, relative);
                    bool isDir = item.Attributes.HasFlag(FileAttributes.Directory);
                    var kind = IsJunction(path, isDir) ? EntryKind.Junction : isDir ? EntryKind.DirectoryLink : EntryKind.FileLink;
                    string target = ResolveMappedLinkTarget(path, isDir, new(root, root));
                    bool map = Path.IsPathFullyQualified(target) && Within(target, root);
                    result.Add(new(relative, kind, FileId: item.Id, LinkTarget: map ? Path.GetRelativePath(root, target) : target, InternalAbsolute: map));
                }
                else if (item.Directory)
                {
                    result.Add(new(relative, EntryKind.Directory, FileId: item.Id));
                    stack.Push(relative);
                }
                else result.Add(new(relative, EntryKind.File, item.Length, item.UtcTicks, item.Id,
                    Mode: OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(Path.Combine(root, relative))));
            }, cancellationToken);
        }
        var entries = result.ToArray();
        if (hashContents)
        {
            var parallel = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) };
            Parallel.For(0, entries.Length, parallel, i =>
            {
                var item = entries[i];
                if (item.Kind == EntryKind.File)
                    entries[i] = item with { Sha256 = HashFile(Path.Combine(root, item.RelativePath), cancellationToken) };
            });
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(entries, hashContents);
    }
}
