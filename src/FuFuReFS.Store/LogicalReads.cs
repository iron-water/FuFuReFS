using System.Buffers;
using System.Text;

namespace FuFuReFS.Store;

/// <summary>The first literal hit on a line. Line and UTF-16 column numbers start at one.</summary>
public sealed record TextMatch(string Path, int Line, int Column);

public sealed partial class LogicalWorkspace
{
    /// <summary>Return the entry itself, including a link, or null if the relative path is absent.</summary>
    public TreeEntry? Stat(string path)
    {
        Check();
        return store.Stat(Head, path);
    }

    /// <summary>List immediate entries in ordinal path order. The empty string denotes the root.</summary>
    public IReadOnlyList<TreeEntry> ListDirectory(string path = "")
    {
        Check();
        string normalized = path == "" ? "" : ReFS.CheckedRelative(path);
        if (store.TryPagedListDirectory(Head, normalized, default, out var paged)) return paged;
        var children = Manifest().ChildrenOf(normalized);
        return children?.Values.ToArray() ?? throw new DirectoryNotFoundException(path);
    }

    /// <summary>Match regular files relative to the root using the same patterns as CloneDirectory.</summary>
    public IReadOnlyList<TreeEntry> Glob(string pattern, CancellationToken ct = default)
    {
        Check();
        ct.ThrowIfCancellationRequested();
        var filter = new PathSelection([pattern], []);
        if (store.TryPagedGlob(Head, pattern, filter, ct, out var paged)) return paged;
        var matches = new List<TreeEntry>();
        foreach (var entry in Manifest().Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Kind == EntryKind.File && filter.Allows(entry.RelativePath, false)) matches.Add(entry);
        }
        return matches;
    }

    /// <summary>Stream selected files with one index validation. The stream is valid only during its callback.</summary>
    public void VisitFiles(Action<TreeEntry, Stream> visit, Func<TreeEntry, bool>? include = null, CancellationToken ct = default)
    {
        Check();
        busy = true;
        try { store.VisitFiles(Head, visit, include, ct); }
        finally { busy = false; }
    }

    /// <summary>Search for a literal within individual lines in ordinal path order. Skip links, non-UTF-8,
    /// NUL-containing and oversized files. Returns at most one hit per line, up to maxMatches in total.</summary>
    public IReadOnlyList<TextMatch> FindText(string text, string pattern = "**", int maxMatches = 100,
        int maxFileBytes = 4 << 20, bool ignoreCase = false, CancellationToken ct = default)
    {
        Check();
        return store.FindText(Head, text, pattern, maxMatches, maxFileBytes, ignoreCase, ct);
    }
}

public sealed partial class SnapshotStore
{
    internal TreeEntry? Stat(GenerationId id, string path)
    {
        using var access = Enter();
        return ReadOne(id, ReFS.CheckedRelative(path), default)?.Entry;
    }

    internal IReadOnlyList<TextMatch> FindText(GenerationId id, string text, string pattern, int maxMatches,
        int maxFileBytes, bool ignoreCase, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        if (text.AsSpan().ContainsAny('\r', '\n', '\0')) throw new ArgumentException("Expected a single line.", nameof(text));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMatches);
        ArgumentOutOfRangeException.ThrowIfNegative(maxFileBytes);
        var filter = new PathSelection([pattern], []);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        using var access = Enter(ct);
        EnsureAvailable(id);
        var state = ReadSnapshot(id, ct);
        var matches = new List<TextMatch>();
        foreach (var entry in state.Tree.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Kind != EntryKind.File || entry.Length == 0 || entry.Length > maxFileBytes ||
                !filter.Allows(entry.RelativePath, false)) continue;
            var item = state.Items.Get(entry.RelativePath)!;
            using var file = OpenOwner(item);
            var buffer = ArrayPool<byte>.Shared.Rent((int)entry.Length);
            try
            {
                var bytes = buffer.AsSpan(0, (int)entry.Length);
                file.ReadExactly(bytes);
                if (bytes.Contains((byte)0)) continue;
                if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
                string decoded;
                try { decoded = StrictUtf8.GetString(bytes); }
                catch (DecoderFallbackException) { continue; }
                int number = 0;
                foreach (var line in decoded.AsSpan().EnumerateLines())
                {
                    ct.ThrowIfCancellationRequested();
                    number++;
                    int col = line.IndexOf(text, comparison);
                    if (col < 0) continue;
                    matches.Add(new(entry.RelativePath, number, col + 1));
                    if (matches.Count >= maxMatches) return matches;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        return matches;
    }
}
