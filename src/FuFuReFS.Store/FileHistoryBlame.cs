using System.Text;

namespace FuFuReFS.Store;

/// <summary>Overall outcome of a blame query. Line attribution itself is reported per line.</summary>
public enum BlameStatus
{
    /// <summary>Lines were attributed; each line carries its own origin.</summary>
    Ok = 0,
    /// <summary>The path holds no entry in the requested generation.</summary>
    Absent = 1,
    /// <summary>The entry is a directory or a link, not a regular file.</summary>
    NotRegularFile = 2,
    /// <summary>The requested generation was marked reclaimed by garbage collection, or its payload is no
    /// longer present in the store.</summary>
    ContentUnavailable = 3,
    /// <summary>The payload is binary, contains NUL or is not valid UTF-8.</summary>
    NotText = 4,
    /// <summary>The payload exceeds <see cref="FileBlameOptions.MaxBytes"/>.</summary>
    TooLarge = 5,
    /// <summary>The file has more lines than <see cref="FileBlameOptions.MaxLines"/>.</summary>
    TooManyLines = 6
}

/// <summary>What a blame query can prove about one line. Only <see cref="Proven"/> names the generation
/// that introduced the line; every other value states why attribution stopped and never guesses.</summary>
public enum BlameOrigin
{
    /// <summary>The line is absent from every readable immediate logical parent's content, so this generation
    /// introduced it into this lineage.</summary>
    Proven = 0,
    /// <summary>The line is present at the oldest generation whose history can be read; the history was cut or
    /// an ancestor manifest is gone, so an older origin cannot be excluded.</summary>
    HistoryBoundary = 1,
    /// <summary>A lineage version could not be compared (its payload was reclaimed, is not text or exceeds the
    /// content bound), so the origin lies somewhere in the unreadable range. The recorded generation is the
    /// newest one where the line could still be read.</summary>
    Unverified = 2,
    /// <summary>The ancestry bound stopped the walk before the origin was located. The recorded generation is
    /// the oldest one inspected where the line is present.</summary>
    LimitReached = 3,
    /// <summary>The line comparison exceeded <see cref="FileBlameOptions.MaxDiffCells"/>. The recorded
    /// generation is where the still-pending line was last read.</summary>
    DiffLimit = 4
}

/// <summary>One attributed line of the blamed version. Line numbers start at one.</summary>
public sealed record BlameLine(int Line, string Text, GenerationId Generation, BlameOrigin Origin,
    DateTime CreatedUtc, GenerationId? MergeParent)
{
    /// <summary>True when <see cref="Origin"/> is <see cref="BlameOrigin.Proven"/>.</summary>
    public bool Verified => Origin == BlameOrigin.Proven;
    /// <summary>Path of the file in <see cref="Generation"/> when <see cref="FileBlameOptions.FollowRenames"/>
    /// is enabled; null otherwise.</summary>
    public string? OriginPath { get; init; }
}

/// <summary>Bounds for one blame query. The line range only limits the returned rows; attribution always
/// examines the whole file so line numbers and correspondences stay exact.</summary>
public sealed record FileBlameOptions
{
    /// <summary>Maximum generations processed by one call. Must be positive. Default 128.</summary>
    public int MaxGenerations { get; init; } = 128;
    /// <summary>Maximum lines the blamed version may contain. Must be positive. Default 20000.</summary>
    public int MaxLines { get; init; } = 20_000;
    /// <summary>Maximum bytes read for one version. Default 8 MiB, like the merge content bound.</summary>
    public long MaxBytes { get; init; } = 8 << 20;
    /// <summary>Shared line-comparison work budget for the whole query. Zero disables every comparison that
    /// would cost a cell. Default 32 million cells.</summary>
    public long MaxDiffCells { get; init; } = 32_000_000;
    /// <summary>First line returned, one-based. Default 1.</summary>
    public int StartLine { get; init; } = 1;
    /// <summary>Number of lines returned from <see cref="StartLine"/>. Zero returns to the end. Default 0.</summary>
    public int LineCount { get; init; }
    /// <summary>Pass each line through every logical parent of a merge generation when it is present there,
    /// and flag which side supplied it. Default true. False follows only the first logical parent, so lines
    /// taken from a merged side are attributed to the merge generation itself.</summary>
    public bool FollowMergedParents { get; init; } = true;
    /// <summary>Follow a file across explicit renames using its persistent LogicalId. Never guesses renames
    /// from matching content hashes; stops honestly at a <see cref="BlameOrigin.HistoryBoundary"/> when a
    /// legacy path-derived entry (without persistent LogicalId) or ambiguous identity prevents proof.
    /// Default false.</summary>
    public bool FollowRenames { get; init; }
}

/// <summary>Result of blaming one version of a path. Lines are ordered by their line number in that version.</summary>
public sealed record FileBlame
{
    public required GenerationId Generation { get; init; }
    public required string Path { get; init; }
    public required BlameStatus Status { get; init; }
    public IReadOnlyList<BlameLine> Lines { get; init; } = [];
    /// <summary>Line count of the blamed version, before <see cref="FileBlameOptions.StartLine"/> and
    /// <see cref="FileBlameOptions.LineCount"/> limited the returned rows.</summary>
    public int TotalLines { get; init; }
    /// <summary>The history end or bound that attribution reached, when it reached one. Null when every line
    /// was proven inside readable versions without touching an end or a bound.</summary>
    public HistoryStop? Stop { get; init; }
    /// <summary>True when every line of the version (not only the returned rows) is <see cref="BlameOrigin.Proven"/>.</summary>
    public bool Complete { get; init; }
    /// <summary>Human-readable summary of why <see cref="Complete"/> is false, or null.</summary>
    public string? Note { get; init; }
}

/// <summary>Line correspondence by longest common subsequence over equal line texts. Shared by blame and
/// file diffs; work is charged against one caller-supplied cell budget.</summary>
internal static class FileLineDiff
{
    internal sealed class DiffBudgetException : Exception;

    /// <summary>For every line of <paramref name="newer"/>, the matched line index in <paramref name="older"/>,
    /// or -1 when no correspondence was proven. Identical inputs map one to one.</summary>
    internal static int[] Map(string[] newer, string[] older, ref long budget, CancellationToken ct)
    {
        var map = new int[newer.Length];
        if (newer.Length == older.Length)
        {
            int common = 0;
            for (; common < newer.Length && newer[common] == older[common]; common++) { }
            if (common == newer.Length)
            {
                for (int i = 0; i < map.Length; i++) map[i] = i;
                return map;
            }
        }
        var pool = new Dictionary<string, int>(StringComparer.Ordinal);
        int[] left = Tokenize(newer, pool);
        int[] right = Tokenize(older, pool);
        var matches = new List<(int Newer, int Older)>();
        Lcs(left, 0, left.Length, right, 0, right.Length, matches, ref budget, ct);
        Array.Fill(map, -1);
        foreach (var (n, o) in matches) map[n] = o;
        return map;
    }

    private static int[] Tokenize(string[] lines, Dictionary<string, int> pool)
    {
        var tokens = new int[lines.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            if (!pool.TryGetValue(lines[i], out int id)) pool[lines[i]] = id = pool.Count;
            tokens[i] = id;
        }
        return tokens;
    }

    // Hirschberg's divide and conquer: linear working memory, exact LCS, charged per computed cell.
    private static void Lcs(int[] a, int a0, int a1, int[] b, int b0, int b1, List<(int, int)> matches,
        ref long budget, CancellationToken ct)
    {
        while (a0 < a1 && b0 < b1 && a[a0] == b[b0]) { matches.Add((a0, b0)); a0++; b0++; }
        int suffix = 0;
        while (a0 < a1 - suffix && b0 < b1 - suffix && a[a1 - 1 - suffix] == b[b1 - 1 - suffix]) suffix++;
        int aEnd = a1 - suffix, bEnd = b1 - suffix;
        int n = aEnd - a0, m = bEnd - b0;
        if (n > 0 && m > 0)
        {
            if (n == 1)
            {
                for (int j = b0; j < bEnd; j++)
                    if (b[j] == a[a0]) { matches.Add((a0, j)); break; }
            }
            else if (m == 1)
            {
                for (int i = a0; i < aEnd; i++)
                    if (a[i] == b[b0]) { matches.Add((i, b0)); break; }
            }
            else
            {
                int middle = a0 + (n >> 1);
                int[] prefix = Prefix(a, a0, middle, b, b0, bEnd, ref budget, ct);
                int[] reversed = Suffix(a, middle, aEnd, b, b0, bEnd, ref budget, ct);
                int best = -1, split = 0;
                for (int j = 0; j <= m; j++)
                {
                    int value = prefix[j] + reversed[m - j];
                    if (value > best) { best = value; split = j; }
                }
                Lcs(a, a0, middle, b, b0, b0 + split, matches, ref budget, ct);
                Lcs(a, middle, aEnd, b, b0 + split, bEnd, matches, ref budget, ct);
            }
        }
        for (int s = 0; s < suffix; s++) matches.Add((aEnd + s, bEnd + s));
    }

    // prefix[j] = LCS length of a[a0..a1) with b[b0..b0+j).
    private static int[] Prefix(int[] a, int a0, int a1, int[] b, int b0, int b1, ref long budget, CancellationToken ct)
    {
        int m = b1 - b0;
        var previous = new int[m + 1];
        var current = new int[m + 1];
        for (int i = a0; i < a1; i++)
        {
            ct.ThrowIfCancellationRequested();
            Charge(ref budget, m);
            int value = a[i];
            current[0] = 0;
            for (int j = 1; j <= m; j++)
                current[j] = value == b[b0 + j - 1] ? previous[j - 1] + 1 : Math.Max(previous[j], current[j - 1]);
            (previous, current) = (current, previous);
        }
        return previous;
    }

    // suffix[t] = LCS length of a[a0..a1) with the last t elements of b[b0..b1).
    private static int[] Suffix(int[] a, int a0, int a1, int[] b, int b0, int b1, ref long budget, CancellationToken ct)
    {
        int m = b1 - b0;
        var previous = new int[m + 1];
        var current = new int[m + 1];
        for (int i = a1 - 1; i >= a0; i--)
        {
            ct.ThrowIfCancellationRequested();
            Charge(ref budget, m);
            int value = a[i];
            current[0] = 0;
            for (int t = 1; t <= m; t++)
                current[t] = value == b[b1 - t] ? previous[t - 1] + 1 : Math.Max(previous[t], current[t - 1]);
            (previous, current) = (current, previous);
        }
        return previous;
    }

    private static void Charge(ref long budget, long cells)
    {
        budget -= cells;
        if (budget < 0) throw new DiffBudgetException();
    }
}

public sealed partial class SnapshotStore
{
    private enum ParentKind { Comparable, Absent, Unreadable, Missing, IdentityBoundary }

    private enum TextRead { Ok, TooLarge, NotText, TooManyLines }

    // Reads one stored version and splits it into lines: strict UTF-8 without NUL, an optional preamble
    // skipped, and line terminators \r\n, \r, \n, U+0085, U+2028 and U+2029. A terminator ends a line, so a
    // file that ends with a newline has no extra empty line and an empty file has no lines at all.
    // Throws InvalidDataException when the payload no longer matches its manifest digest.
    private TextRead TryReadVersionLines(Item item, long maxBytes, int maxLines, out string[] lines)
    {
        lines = [];
        if (item.Entry.Kind != EntryKind.File || item.Entry.Length > maxBytes) return TextRead.TooLarge;
        byte[] bytes = ReadPayloadVerified(item);
        if (bytes.AsSpan().Contains((byte)0)) return TextRead.NotText;
        var content = bytes.AsSpan();
        if (content.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
        string decoded;
        try { decoded = StrictUtf8.GetString(content); }
        catch (DecoderFallbackException) { return TextRead.NotText; }
        var parsed = new List<string>();
        int start = 0, at = 0;
        while (at < decoded.Length)
        {
            char c = decoded[at];
            if (c is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029'))
            {
                at++;
                continue;
            }
            if (parsed.Count >= maxLines) return TextRead.TooManyLines;
            parsed.Add(decoded[start..at]);
            at += c == '\r' && at + 1 < decoded.Length && decoded[at + 1] == '\n' ? 2 : 1;
            start = at;
        }
        if (start < decoded.Length)
        {
            if (parsed.Count >= maxLines) return TextRead.TooManyLines;
            parsed.Add(decoded[start..]);
        }
        lines = parsed.ToArray();
        return TextRead.Ok;
    }

    /// <summary>Attribute every line of one file version to the generation that introduced it. The ancestry
    /// walk follows logical parents per line, so a line taken from a merged side is proven in that side's
    /// history and flagged with <see cref="BlameLine.MergeParent"/>. A line is only reported as
    /// <see cref="BlameOrigin.Proven"/> when the readable content of every immediate logical parent lacks it;
    /// reclaimed payloads, cut or missing history and caller bounds produce explicit non-proven origins.
    /// The store's shared read lock is held for the whole query.</summary>
    public FileBlame GetFileBlame(string branch, string path, FileBlameOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        using var access = Enter(ct);
        return FileBlameCore(Head(branch), path, options ?? new(), ct);
    }

    /// <summary>Attribute every line of one stored file version to the generations that introduced them.</summary>
    public FileBlame GetFileBlame(GenerationId generation, string path, FileBlameOptions? options = null, CancellationToken ct = default)
    {
        _ = generation.Key;
        using var access = Enter(ct);
        return FileBlameCore(generation, path, options ?? new(), ct);
    }

    private FileBlame FileBlameCore(GenerationId target, string path, FileBlameOptions options, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxGenerations, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLines, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDiffCells);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.StartLine, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.LineCount);
        string relative = ReFS.CheckedRelative(path);
        if (options.FollowRenames) return FileBlameFollowRenamesCore(target, relative, options, ct);
        var walk = new FileHistoryWalk(this, relative, ct);
        if (!walk.TryVisit(target, out _, out var root))
            throw new FileNotFoundException("Generation manifest not found: " + target, relative);
        FileBlame Outcome(BlameStatus status, string? note) => new()
        {
            Generation = target, Path = relative, Status = status, Note = note
        };
        if (root is null) return Outcome(BlameStatus.Absent, "The path is absent in this generation.");
        if (root.Entry.Kind != EntryKind.File) return Outcome(BlameStatus.NotRegularFile, "The entry is " + root.Entry.Kind + ".");
        if (!VersionAvailable(target, root, ct)) return Outcome(BlameStatus.ContentUnavailable, "The version is marked reclaimed or its payload is no longer retained.");
        var read = TryReadVersionLines(root, options.MaxBytes, options.MaxLines, out var lines);
        if (read == TextRead.TooLarge) return Outcome(BlameStatus.TooLarge, "The payload exceeds MaxBytes.");
        if (read == TextRead.NotText) return Outcome(BlameStatus.NotText, "The payload is binary, contains NUL or is not valid UTF-8.");
        if (read == TextRead.TooManyLines) return Outcome(BlameStatus.TooManyLines, "The file has more lines than MaxLines.");
        int total = lines.Length;
        if (total == 0)
            return new FileBlame { Generation = target, Path = relative, Status = BlameStatus.Ok, Complete = true };

        var where = new GenerationId[total];
        var origin = new BlameOrigin[total];
        var merge = new GenerationId?[total];
        var resolved = new bool[total];
        HistoryStop? stop = null;

        void Resolve(int head, GenerationId generation, BlameOrigin why)
        {
            if (resolved[head]) return;
            resolved[head] = true;
            where[head] = generation;
            origin[head] = why;
            var revision = walk.RevisionOf(generation);
            if (why == BlameOrigin.HistoryBoundary)
                stop ??= revision.HistoryTruncated ? HistoryStop.Truncated : HistoryStop.MissingManifest;
            else if (why == BlameOrigin.LimitReached || why == BlameOrigin.DiffLimit) stop = HistoryStop.Limit;
            else if (why == BlameOrigin.Proven && revision.LogicalParents.Length == 0 && !revision.HistoryTruncated) stop ??= HistoryStop.Root;
        }

        var work = new Dictionary<GenerationId, List<(int Head, int Index)>>();
        var queue = new Queue<GenerationId>();
        var texts = new Dictionary<(GenerationId Owner, string Path, string? Sha, long Length), string[]?>();

        void Pass(int head, GenerationId to, int index, GenerationId? mergeParent)
        {
            if (mergeParent is { } mark && merge[head] is null) merge[head] = mark;
            if (!work.TryGetValue(to, out var list))
            {
                list = [];
                work[to] = list;
                queue.Enqueue(to);
            }
            list.Add((head, index));
        }

        // Reads and parses one generation's content once per payload. Null means the version cannot take
        // part in a comparison: the generation is marked reclaimed, its payload is gone, or the content is
        // not text within the bounds. An expired owner's payload is still usable for a retained generation
        // that references it; the generation's own marker is what decides.
        string[]? LinesOf(GenerationId generation, Item item)
        {
            if (!VersionAvailable(generation, item, ct)) return null;
            var key = (item.Owner ?? default, item.SourcePath, item.Entry.Sha256, item.Entry.Length);
            if (texts.TryGetValue(key, out var cached)) return cached;
            string[]? text = null;
            if (TryReadVersionLines(item, options.MaxBytes, options.MaxLines, out var parsed) == TextRead.Ok)
                text = parsed;
            texts[key] = text;
            return text;
        }

        void Drain(BlameOrigin why)
        {
            foreach (var (generation, list) in work)
                foreach (var (head, _) in list)
                    Resolve(head, generation, why);
            work.Clear();
            queue.Clear();
        }

        var start = new List<(int Head, int Index)>(total);
        for (int i = 0; i < total; i++) start.Add((i, i));
        work[target] = start;
        queue.Enqueue(target);
        long budget = options.MaxDiffCells;
        int processed = 0;
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (processed >= options.MaxGenerations)
            {
                Drain(BlameOrigin.LimitReached);
                break;
            }
            var current = queue.Dequeue();
            if (!work.Remove(current, out var entries)) continue;
            processed++;
            var revision = walk.RevisionOf(current);
            string[]? currentLines = current == target ? lines
                : walk.TryVisit(current, out _, out var currentItem) && currentItem is not null ? LinesOf(current, currentItem) : null;
            if (currentLines is null)
            {
                // Within one locked query a generation that accepted a line stays readable; never guess if not.
                foreach (var (head, _) in entries) Resolve(head, current, BlameOrigin.Unverified);
                continue;
            }
            var parents = revision.LogicalParents;
            int parentCount = parents.Length == 0 || options.FollowMergedParents ? parents.Length : 1;
            var kinds = new ParentKind[parentCount];
            var parentLines = new string[]?[parentCount];
            var maps = new int[]?[parentCount];
            for (int p = 0; p < parentCount; p++)
            {
                if (!walk.TryVisit(parents[p], out _, out var state))
                {
                    kinds[p] = ParentKind.Missing;
                    continue;
                }
                if (state is null || state.Entry.Kind != EntryKind.File)
                {
                    kinds[p] = ParentKind.Absent;
                    continue;
                }
                var text = LinesOf(parents[p], state);
                parentLines[p] = text;
                kinds[p] = text is null ? ParentKind.Unreadable : ParentKind.Comparable;
            }
            try
            {
                foreach (var (head, index) in entries)
                {
                    if (resolved[head]) continue;
                    bool passed = false, unreadable = false, missingParent = false;
                    for (int p = 0; p < parentCount && !passed; p++)
                    {
                        switch (kinds[p])
                        {
                            case ParentKind.Missing:
                                missingParent = true;
                                break;
                            case ParentKind.Unreadable:
                                unreadable = true;
                                break;
                            case ParentKind.Absent:
                                break;
                            default:
                                int at = (maps[p] ??= FileLineDiff.Map(currentLines, parentLines[p]!, ref budget, ct))[index];
                                if (at >= 0)
                                {
                                    Pass(head, parents[p], at, p == 1 ? parents[p] : null);
                                    passed = true;
                                }
                                break;
                        }
                    }
                    if (passed) continue;
                    if (unreadable) Resolve(head, current, BlameOrigin.Unverified);
                    else if (missingParent || revision.HistoryTruncated) Resolve(head, current, BlameOrigin.HistoryBoundary);
                    else Resolve(head, current, BlameOrigin.Proven);
                }
            }
            catch (FileLineDiff.DiffBudgetException)
            {
                foreach (var (head, _) in entries) Resolve(head, current, BlameOrigin.DiffLimit);
                Drain(BlameOrigin.DiffLimit);
                break;
            }
        }

        bool complete = true;
        int first = Math.Min(options.StartLine - 1, total);
        int take = options.LineCount == 0 ? total - first : Math.Min(options.LineCount, total - first);
        var rows = new List<BlameLine>(take);
        int unverified = 0, boundary = 0, limited = 0, diff = 0;
        for (int i = 0; i < total; i++)
        {
            if (origin[i] != BlameOrigin.Proven) complete = false;
            switch (origin[i])
            {
                case BlameOrigin.Unverified: unverified++; break;
                case BlameOrigin.HistoryBoundary: boundary++; break;
                case BlameOrigin.LimitReached: limited++; break;
                case BlameOrigin.DiffLimit: diff++; break;
            }
            if (i < first || i >= first + take) continue;
            rows.Add(new BlameLine(i + 1, lines[i], where[i], origin[i], walk.RevisionOf(where[i]).CreatedUtc, merge[i]));
        }
        var parts = new List<string>();
        if (boundary > 0) parts.Add(boundary + " line(s) predate the readable history");
        if (unverified > 0) parts.Add(unverified + " line(s) cross an unavailable version");
        if (limited > 0) parts.Add(limited + " line(s) stopped at the ancestry bound");
        if (diff > 0) parts.Add(diff + " line(s) stopped at the diff budget");
        return new FileBlame
        {
            Generation = target,
            Path = relative,
            Status = BlameStatus.Ok,
            Lines = rows.AsReadOnly(),
            TotalLines = total,
            Stop = stop,
            Complete = complete,
            Note = parts.Count == 0 ? null : string.Join("; ", parts) + "."
        };
    }

    private FileBlame FileBlameFollowRenamesCore(GenerationId target, string relative, FileBlameOptions options, CancellationToken ct)
    {
        var revisions = new Dictionary<GenerationId, Revision>();
        var missing = new HashSet<GenerationId>();
        var snapshots = new Dictionary<GenerationId, (Dictionary<string, Item> ByPath, Dictionary<Guid, List<Item>> ByLogicalId, bool HasLegacy)>();

        bool TryLoadRevision(GenerationId id, out Revision revision)
        {
            if (revisions.TryGetValue(id, out revision!)) return true;
            if (missing.Contains(id)) { revision = null!; return false; }
            try
            {
                revision = ReadRevision(id);
                revisions[id] = revision;
                return true;
            }
            catch (FileNotFoundException) { missing.Add(id); revision = null!; return false; }
            catch (DirectoryNotFoundException) { missing.Add(id); revision = null!; return false; }
        }

        (Dictionary<string, Item> ByPath, Dictionary<Guid, List<Item>> ByLogicalId, bool HasLegacy) LoadIndexed(GenerationId id)
        {
            if (snapshots.TryGetValue(id, out var cached)) return cached;
            var snap = ReadSnapshot(id, ct);
            var byPath = new Dictionary<string, Item>(snap.Items.Count, ReFS.PathComparer);
            var byId = new Dictionary<Guid, List<Item>>(snap.Items.Count);
            bool hasLegacy = false;
            foreach (var item in snap.Items.Values)
            {
                ct.ThrowIfCancellationRequested();
                byPath[item.Path] = item;
                if (item.LogicalId == Guid.Empty)
                {
                    if (item.Entry.Kind == EntryKind.File) hasLegacy = true;
                }
                else
                {
                    if (!byId.TryGetValue(item.LogicalId, out var list)) byId[item.LogicalId] = list = [];
                    list.Add(item);
                }
            }
            cached = (byPath, byId, hasLegacy);
            snapshots[id] = cached;
            return cached;
        }

        Item? ResolveItemAtPath(GenerationId id, string itemPath)
        {
            if (snapshots.TryGetValue(id, out var cached))
                return cached.ByPath.GetValueOrDefault(itemPath);
            // Fast single-path delta walk before falling back to full snapshot only when a rename lookup is needed.
            var seen = new HashSet<GenerationId>();
            var current = revisions[id];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (!seen.Add(current.Id)) throw new InvalidDataException("Broken generation chain.");
                foreach (var u in current.Updates)
                    if (ReFS.PathComparer.Equals(u.Path, itemPath)) return u;
                foreach (var r in current.Removed)
                    if (ReFS.PathComparer.Equals(r, itemPath)) return null;
                if (current.StorageParent is not { } parent) return null;
                if (!TryLoadRevision(parent, out var older))
                    throw new InvalidDataException("Stored delta chain is missing a manifest: " + parent);
                if (older.Depth + 1 != current.Depth) throw new InvalidDataException("Broken generation chain.");
                current = older;
            }
        }

        if (!TryLoadRevision(target, out _))
            throw new FileNotFoundException("Generation manifest not found: " + target, relative);
        var root = ResolveItemAtPath(target, relative);
        FileBlame Outcome(BlameStatus status, string? note) => new()
        {
            Generation = target, Path = relative, Status = status, Note = note
        };
        if (root is null) return Outcome(BlameStatus.Absent, "The path is absent in this generation.");
        if (root.Entry.Kind != EntryKind.File) return Outcome(BlameStatus.NotRegularFile, "The entry is " + root.Entry.Kind + ".");
        if (!VersionAvailable(target, root, ct)) return Outcome(BlameStatus.ContentUnavailable, "The version is marked reclaimed or its payload is no longer retained.");
        var read = TryReadVersionLines(root, options.MaxBytes, options.MaxLines, out var lines);
        if (read == TextRead.TooLarge) return Outcome(BlameStatus.TooLarge, "The payload exceeds MaxBytes.");
        if (read == TextRead.NotText) return Outcome(BlameStatus.NotText, "The payload is binary, contains NUL or is not valid UTF-8.");
        if (read == TextRead.TooManyLines) return Outcome(BlameStatus.TooManyLines, "The file has more lines than MaxLines.");
        int total = lines.Length;
        if (total == 0)
            return new FileBlame { Generation = target, Path = relative, Status = BlameStatus.Ok, Complete = true };

        var where = new GenerationId[total];
        var wherePath = new string[total];
        var origin = new BlameOrigin[total];
        var merge = new GenerationId?[total];
        var resolved = new bool[total];
        HistoryStop? stop = null;
        int identityBoundaryLines = 0;

        void Resolve(int head, GenerationId generation, string resolvedPath, BlameOrigin why, bool identityBoundary = false)
        {
            if (resolved[head]) return;
            resolved[head] = true;
            where[head] = generation;
            wherePath[head] = resolvedPath;
            origin[head] = why;
            var revision = revisions[generation];
            if (why == BlameOrigin.HistoryBoundary)
            {
                if (identityBoundary) identityBoundaryLines++;
                else stop ??= revision.HistoryTruncated ? HistoryStop.Truncated : HistoryStop.MissingManifest;
            }
            else if (why == BlameOrigin.LimitReached || why == BlameOrigin.DiffLimit) stop = HistoryStop.Limit;
            else if (why == BlameOrigin.Proven && revision.LogicalParents.Length == 0 && !revision.HistoryTruncated) stop ??= HistoryStop.Root;
        }

        var work = new Dictionary<(GenerationId Generation, string Path), List<(int Head, int Index)>>();
        var queue = new Queue<(GenerationId Generation, string Path)>();
        var texts = new Dictionary<(GenerationId Owner, string Path, string? Sha, long Length), string[]?>();

        void Pass(int head, GenerationId to, string toPath, int index, GenerationId? mergeParent)
        {
            if (mergeParent is { } mark && merge[head] is null) merge[head] = mark;
            var key = (to, toPath);
            if (!work.TryGetValue(key, out var list))
            {
                list = [];
                work[key] = list;
                queue.Enqueue(key);
            }
            list.Add((head, index));
        }

        string[]? LinesOf(GenerationId generation, Item item)
        {
            if (!VersionAvailable(generation, item, ct)) return null;
            var key = (item.Owner ?? default, item.SourcePath, item.Entry.Sha256, item.Entry.Length);
            if (texts.TryGetValue(key, out var cached)) return cached;
            string[]? text = null;
            if (TryReadVersionLines(item, options.MaxBytes, options.MaxLines, out var parsed) == TextRead.Ok)
                text = parsed;
            texts[key] = text;
            return text;
        }

        void Drain(BlameOrigin why)
        {
            foreach (var ((generation, nodePath), list) in work)
                foreach (var (head, _) in list)
                    Resolve(head, generation, nodePath, why);
            work.Clear();
            queue.Clear();
        }

        var start = new List<(int Head, int Index)>(total);
        for (int i = 0; i < total; i++) start.Add((i, i));
        var startKey = (target, root.Path);
        work[startKey] = start;
        queue.Enqueue(startKey);
        long budget = options.MaxDiffCells;
        int processed = 0;
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (processed >= options.MaxGenerations)
            {
                Drain(BlameOrigin.LimitReached);
                break;
            }
            var node = queue.Dequeue();
            if (!work.Remove(node, out var entries)) continue;
            var (current, currentPath) = node;
            processed++;
            var revision = revisions[current];
            var currentItem = current == target && ReFS.PathComparer.Equals(currentPath, root.Path)
                ? root : ResolveItemAtPath(current, currentPath);
            string[]? currentLines = current == target && ReFS.PathComparer.Equals(currentPath, root.Path)
                ? lines : currentItem is not null ? LinesOf(current, currentItem) : null;
            if (currentItem is null || currentLines is null)
            {
                foreach (var (head, _) in entries) Resolve(head, current, currentPath, BlameOrigin.Unverified);
                continue;
            }
            var parents = revision.LogicalParents;
            int parentCount = parents.Length == 0 || options.FollowMergedParents ? parents.Length : 1;
            var kinds = new ParentKind[parentCount];
            var parentLines = new string[]?[parentCount];
            var parentPaths = new string?[parentCount];
            var maps = new int[]?[parentCount];
            for (int p = 0; p < parentCount; p++)
            {
                var parentGen = parents[p];
                if (!TryLoadRevision(parentGen, out _))
                {
                    kinds[p] = ParentKind.Missing;
                    continue;
                }
                var samePath = ResolveItemAtPath(parentGen, currentPath);
                Item? matched = null;
                if (currentItem.LogicalId != Guid.Empty)
                {
                    if (samePath is { Entry.Kind: EntryKind.File } && samePath.LogicalId == currentItem.LogicalId)
                    {
                        matched = samePath;
                    }
                    else
                    {
                        // Look up the persistent LogicalId across the parent generation; never infer by content hash.
                        var parentSnap = LoadIndexed(parentGen);
                        if (parentSnap.ByLogicalId.TryGetValue(currentItem.LogicalId, out var candidates))
                        {
                            if (candidates.Count > 1)
                            {
                                kinds[p] = ParentKind.IdentityBoundary;
                                continue;
                            }
                            if (candidates[0].Entry.Kind == EntryKind.File) matched = candidates[0];
                            else { kinds[p] = ParentKind.Absent; continue; }
                        }
                        else if (parentSnap.HasLegacy)
                        {
                            // Parent contains pre-identity legacy v2 files (LogicalId absent / path-derived):
                            // rename continuity cannot be proven across the legacy boundary.
                            kinds[p] = ParentKind.IdentityBoundary;
                            continue;
                        }
                        else
                        {
                            kinds[p] = ParentKind.Absent;
                            continue;
                        }
                    }
                }
                else
                {
                    // Legacy path-derived entry (no persistent LogicalId): same-path match is allowed,
                    // but absence cannot distinguish creation from an unrecorded legacy rename.
                    if (samePath is { Entry.Kind: EntryKind.File })
                        matched = samePath;
                    else
                    {
                        kinds[p] = ParentKind.IdentityBoundary;
                        continue;
                    }
                }
                var text = LinesOf(parentGen, matched);
                parentLines[p] = text;
                parentPaths[p] = matched.Path;
                kinds[p] = text is null ? ParentKind.Unreadable : ParentKind.Comparable;
            }
            try
            {
                foreach (var (head, index) in entries)
                {
                    if (resolved[head]) continue;
                    bool passed = false, unreadable = false, missingParent = false, identityBoundary = false;
                    for (int p = 0; p < parentCount && !passed; p++)
                    {
                        switch (kinds[p])
                        {
                            case ParentKind.Missing:
                                missingParent = true;
                                break;
                            case ParentKind.IdentityBoundary:
                                identityBoundary = true;
                                break;
                            case ParentKind.Unreadable:
                                unreadable = true;
                                break;
                            case ParentKind.Absent:
                                break;
                            default:
                                int at = (maps[p] ??= FileLineDiff.Map(currentLines, parentLines[p]!, ref budget, ct))[index];
                                if (at >= 0)
                                {
                                    Pass(head, parents[p], parentPaths[p]!, at, p == 1 ? parents[p] : null);
                                    passed = true;
                                }
                                break;
                        }
                    }
                    if (passed) continue;
                    if (unreadable) Resolve(head, current, currentPath, BlameOrigin.Unverified);
                    else if (missingParent || revision.HistoryTruncated) Resolve(head, current, currentPath, BlameOrigin.HistoryBoundary);
                    else if (identityBoundary) Resolve(head, current, currentPath, BlameOrigin.HistoryBoundary, identityBoundary: true);
                    else Resolve(head, current, currentPath, BlameOrigin.Proven);
                }
            }
            catch (FileLineDiff.DiffBudgetException)
            {
                foreach (var (head, _) in entries) Resolve(head, current, currentPath, BlameOrigin.DiffLimit);
                Drain(BlameOrigin.DiffLimit);
                break;
            }
        }

        bool complete = true;
        int first = Math.Min(options.StartLine - 1, total);
        int take = options.LineCount == 0 ? total - first : Math.Min(options.LineCount, total - first);
        var rows = new List<BlameLine>(take);
        int unverified = 0, boundary = 0, limited = 0, diff = 0;
        for (int i = 0; i < total; i++)
        {
            if (origin[i] != BlameOrigin.Proven) complete = false;
            switch (origin[i])
            {
                case BlameOrigin.Unverified: unverified++; break;
                case BlameOrigin.HistoryBoundary: boundary++; break;
                case BlameOrigin.LimitReached: limited++; break;
                case BlameOrigin.DiffLimit: diff++; break;
            }
            if (i < first || i >= first + take) continue;
            rows.Add(new BlameLine(i + 1, lines[i], where[i], origin[i], revisions[where[i]].CreatedUtc, merge[i])
            {
                OriginPath = wherePath[i]
            });
        }
        var parts = new List<string>();
        int historyCut = boundary - identityBoundaryLines;
        if (historyCut > 0) parts.Add(historyCut + " line(s) predate the readable history");
        if (identityBoundaryLines > 0) parts.Add(identityBoundaryLines + " line(s) reached a legacy or ambiguous identity boundary");
        if (unverified > 0) parts.Add(unverified + " line(s) cross an unavailable version");
        if (limited > 0) parts.Add(limited + " line(s) stopped at the ancestry bound");
        if (diff > 0) parts.Add(diff + " line(s) stopped at the diff budget");
        return new FileBlame
        {
            Generation = target,
            Path = relative,
            Status = BlameStatus.Ok,
            Lines = rows.AsReadOnly(),
            TotalLines = total,
            Stop = stop,
            Complete = complete,
            Note = parts.Count == 0 ? null : string.Join("; ", parts) + "."
        };
    }
}
