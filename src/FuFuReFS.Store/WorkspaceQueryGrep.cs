using System.Text;
using System.Text.RegularExpressions;

namespace FuFuReFS.Store;

public sealed partial class LogicalWorkspace
{
    /// <summary>Search regular files in ordinal path order for a literal or a regular expression. Each line
    /// reports at most one hit, the first match in that line; Multiline matches the whole decoded file instead.
    /// Links, binary files, invalid UTF-8 and oversized files are skipped and counted. A cursor resumes after the
    /// last scanned position and is bound to this observation and to every request parameter. Logical pages pin
    /// one validated snapshot for the whole page and locate files by exact item instead of per-file manifest
    /// checks; a damaged stored payload fails with InvalidDataException rather than being skipped.</summary>
    public WorkspaceGrepPage Grep(WorkspaceGrepRequest request, WorkspaceGrepCursor? after = null, CancellationToken ct = default)
    {
        EnsureQueryable();
        var (filter, regex) = PrepareGrep(request);
        string parameters = GrepParameters(request);
        if (after != null) RequireParameters(parameters, after.Parameters, "grep");
        return GrepCore(request, filter, regex, parameters, after?.After, after?.Line ?? 1, after?.Snapshot, ct);
    }

    /// <summary>Continue a grep page with the request the cursor was created with.</summary>
    public WorkspaceGrepPage Grep(WorkspaceGrepCursor after, CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentNullException.ThrowIfNull(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(after.Line);
        var (filter, regex) = PrepareGrep(after.Request);
        string parameters = GrepParameters(after.Request);
        RequireParameters(parameters, after.Parameters, "grep");
        return GrepCore(after.Request, filter, regex, parameters, after.After, after.Line, after.Snapshot, ct);
    }

    private static (PathSelection Filter, Regex? Regex) PrepareGrep(WorkspaceGrepRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.Pattern)) throw new ArgumentException("Pattern must not be empty.");
        if (request.Include is null || request.Include.Count == 0) throw new ArgumentException("At least one include rule is required.");
        if (request.Exclude is null) throw new ArgumentException("Exclude must not be null; use an empty list.");
        ArgumentOutOfRangeException.ThrowIfNegative(request.Before);
        ArgumentOutOfRangeException.ThrowIfNegative(request.After);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxMatches);
        ArgumentOutOfRangeException.ThrowIfNegative(request.MaxFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxBytesScanned);
        if (request.RegexTimeout <= TimeSpan.Zero || request.RegexTimeout == Regex.InfiniteMatchTimeout ||
            request.RegexTimeout > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(request), "RegexTimeout must be a positive finite match timeout.");
        if (!request.Regex && !request.Multiline && request.Pattern.AsSpan().ContainsAny('\r', '\n', '\0'))
            throw new ArgumentException("Expected a single line; enable Multiline to match line breaks.");
        var filter = new PathSelection(request.Include, request.Exclude);
        if (!request.Regex) return (filter, null);
        var options = RegexOptions.CultureInvariant;
        if (request.IgnoreCase) options |= RegexOptions.IgnoreCase;
        if (request.Multiline) options |= RegexOptions.Multiline | RegexOptions.Singleline;
        return (filter, new Regex(request.Pattern, options, request.RegexTimeout));
    }

    private WorkspaceGrepPage GrepCore(WorkspaceGrepRequest request, PathSelection filter, Regex? regex, string parameters,
        string? afterPath, int afterLine, WorkspaceQuerySnapshot? pinned, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = QueryReader.Open(this, ct, out var manifest);
        var snapshot = CaptureSnapshot(manifest, reader.Source);
        if (pinned != null) RequireSameSnapshot(pinned, snapshot, "grep");

        // Entries are already in ordinal order, so the page walks the manifest directly from the cursor
        // breakpoint without materializing all candidates.
        var entries = manifest.Entries;
        int start = 0;
        if (afterPath != null)
        {
            start = FirstAtOrAfter(entries, afterPath);
            if (start == entries.Count || !string.Equals(entries[start].RelativePath, afterPath, StringComparison.Ordinal))
                throw new InvalidOperationException("The grep cursor no longer names a candidate file: " + afterPath);
        }

        var hits = new List<WorkspaceGrepHit>();
        int filesScanned = 0, filesMatched = 0, skippedTooLarge = 0, skippedBinary = 0, skippedInvalidUtf8 = 0;
        int skippedReadErrors = 0, skippedLinks = 0, timeouts = 0;
        long bytesScanned = 0;
        bool budgetExhausted = false, hitLimitReached = false;
        WorkspaceGrepCursor? next = null;
        var comparison = request.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        for (int index = start; index < entries.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[index];
            if (entry.Kind != EntryKind.File)
            {
                if (entry.Kind != EntryKind.Directory && filter.Allows(entry.RelativePath, entry.Kind == EntryKind.DirectoryLink))
                    skippedLinks++;
                continue;
            }
            if (!filter.Allows(entry.RelativePath, false)) continue;
            string path = entry.RelativePath;
            int startLine = index == start && afterPath != null ? Math.Max(1, afterLine) : 1;
            // The budget stops at file boundaries. The first file of a page is always scanned so pages advance.
            if (filesScanned > 0 && bytesScanned + entry.Length > request.MaxBytesScanned)
            {
                budgetExhausted = true;
                next = new WorkspaceGrepCursor(snapshot, parameters, request, path, 1);
                break;
            }
            if (entry.Length > request.MaxFileBytes) { skippedTooLarge++; continue; }
            byte[] bytes;
            try { bytes = reader.ReadAll(entry, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                skippedReadErrors++;
                continue;
            }
            filesScanned++;
            bytesScanned += bytes.Length;
            if (Array.IndexOf(bytes, (byte)0) >= 0) { skippedBinary++; continue; }
            string text;
            try { text = DecodeStrict(bytes); }
            catch (DecoderFallbackException) { skippedInvalidUtf8++; continue; }
            var body = new GrepText(text);
            int remaining = request.MaxMatches - hits.Count;
            var found = body.Find(request, regex, comparison, startLine, remaining + 1, out bool timedOut);
            if (timedOut) timeouts++;
            int add = Math.Min(remaining, found.Count);
            for (int i = 0; i < add; i++) hits.Add(body.Hit(path, found[i], request));
            if (add > 0) filesMatched++;
            if (found.Count > add)
            {
                // One further match exists past the requested count: the next page starts at its line.
                hitLimitReached = true;
                next = new WorkspaceGrepCursor(snapshot, parameters, request, path, found[add].Line);
                break;
            }
        }
        var stats = new WorkspaceGrepStats(filesScanned, filesMatched, bytesScanned, hits.Count, skippedLinks, skippedTooLarge,
            skippedBinary, skippedInvalidUtf8, skippedReadErrors, timeouts, budgetExhausted, hitLimitReached);
        return new(snapshot, hits, stats, next);
    }

    /// <summary>Index of the first entry in ordinal order that is not before the cursor path.</summary>
    private static int FirstAtOrAfter(IReadOnlyList<TreeEntry> entries, string path)
    {
        int low = 0, high = entries.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (string.CompareOrdinal(entries[middle].RelativePath, path) < 0) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static string DecodeStrict(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.StartsWith(Encoding.UTF8.Preamble)) span = span[Encoding.UTF8.Preamble.Length..];
        return SnapshotStore.StrictUtf8.GetString(span);
    }

    private static string GrepParameters(WorkspaceGrepRequest request) =>
        "grep|" + request.Pattern.Length + ":" + request.Pattern + "|regex=" + (request.Regex ? 1 : 0) +
        "|ignoreCase=" + (request.IgnoreCase ? 1 : 0) + "|multiline=" + (request.Multiline ? 1 : 0) +
        "|before=" + request.Before + "|after=" + request.After + "|maxMatches=" + request.MaxMatches +
        "|maxFileBytes=" + request.MaxFileBytes + "|maxBytes=" + request.MaxBytesScanned + "|timeout=" + request.RegexTimeout.Ticks +
        "|include=" + JoinPatterns(request.Include) + "|exclude=" + JoinPatterns(request.Exclude);

    /// <summary>Decoded text with the line boundaries of MemoryExtensions.EnumerateLines.</summary>
    private sealed class GrepText
    {
        private readonly string text;
        private readonly int[] starts;
        private readonly int[] lengths;

        internal GrepText(string text)
        {
            this.text = text;
            var bounds = new List<(int Start, int Length)>();
            int position = 0, lineStart = 0;
            while (position < text.Length)
            {
                char current = text[position];
                if (current != '\r' && current != '\n') { position++; continue; }
                bounds.Add((lineStart, position - lineStart));
                position += current == '\r' && position + 1 < text.Length && text[position + 1] == '\n' ? 2 : 1;
                lineStart = position;
            }
            if (lineStart < text.Length) bounds.Add((lineStart, text.Length - lineStart));
            starts = new int[bounds.Count];
            lengths = new int[bounds.Count];
            for (int i = 0; i < bounds.Count; i++) (starts[i], lengths[i]) = bounds[i];
        }

        internal int Count => starts.Length;

        internal List<GrepMatch> Find(WorkspaceGrepRequest request, Regex? regex, StringComparison comparison, int startLine,
            int maxHits, out bool timedOut)
        {
            timedOut = false;
            var found = new List<GrepMatch>();
            try
            {
                if (request.Multiline) FindAcrossLines(request, regex, comparison, startLine, maxHits, found);
                else FindWithinLines(request, regex, comparison, startLine, maxHits, found);
            }
            catch (RegexMatchTimeoutException) { timedOut = true; }
            return found;
        }

        internal WorkspaceGrepHit Hit(string path, GrepMatch match, WorkspaceGrepRequest request)
        {
            var before = new List<WorkspaceTextLine>();
            for (int index = Math.Max(0, match.Line - 1 - request.Before); index < match.Line - 1 && index < starts.Length; index++)
                before.Add(new(index + 1, LineText(index)));
            var after = new List<WorkspaceTextLine>();
            int limit = request.After >= starts.Length ? starts.Length : Math.Min(starts.Length, match.EndLine + request.After);
            for (int index = match.EndLine; index < limit; index++) after.Add(new(index + 1, LineText(index)));
            return new(path, match.Line, match.Column, match.EndLine, match.EndColumn, match.Text, LineText(match.Line - 1),
                before, after);
        }

        private void FindWithinLines(WorkspaceGrepRequest request, Regex? regex, StringComparison comparison, int startLine,
            int maxHits, List<GrepMatch> found)
        {
            for (int index = startLine - 1; index < starts.Length && found.Count < maxHits; index++)
            {
                string line = text.Substring(starts[index], lengths[index]);
                if (regex != null)
                {
                    var match = regex.Match(line);
                    if (!match.Success) continue;
                    found.Add(new(index + 1, match.Index + 1, index + 1, match.Index + match.Length + 1, match.Value));
                }
                else
                {
                    int column = line.IndexOf(request.Pattern, comparison);
                    if (column < 0) continue;
                    found.Add(new(index + 1, column + 1, index + 1, column + request.Pattern.Length + 1,
                        line.Substring(column, request.Pattern.Length)));
                }
            }
        }

        private void FindAcrossLines(WorkspaceGrepRequest request, Regex? regex, StringComparison comparison, int startLine,
            int maxHits, List<GrepMatch> found)
        {
            int position = startLine <= 1 || starts.Length == 0 ? 0 : starts[Math.Min(startLine - 1, starts.Length - 1)];
            int reported = startLine - 1;
            while (found.Count < maxHits)
            {
                int index, length;
                string value;
                if (regex != null)
                {
                    var match = regex.Match(text, position);
                    if (!match.Success) return;
                    index = match.Index;
                    length = match.Length;
                    value = match.Value;
                }
                else
                {
                    index = text.IndexOf(request.Pattern, position, comparison);
                    if (index < 0) return;
                    length = request.Pattern.Length;
                    value = text.Substring(index, length);
                }
                var (line, column) = StartPosition(index);
                if (line > reported)
                {
                    reported = line;
                    var (endLine, endColumn) = EndPosition(index + length);
                    found.Add(new(line, column, endLine, endColumn, value));
                }
                position = index + Math.Max(1, length);
                if (position > text.Length) return;
            }
        }

        private string LineText(int index) => index < 0 || index >= starts.Length ? "" : text.Substring(starts[index], lengths[index]);

        private int LineOf(int offset)
        {
            int low = 0, high = starts.Length - 1;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                if (starts[middle] <= offset) low = middle;
                else high = middle - 1;
            }
            return low;
        }

        private (int Line, int Column) StartPosition(int offset)
        {
            if (starts.Length == 0) return (1, 1);
            int index = LineOf(offset);
            return (index + 1, offset - starts[index] + 1);
        }

        private (int Line, int Column) EndPosition(int offset)
        {
            if (starts.Length == 0) return (1, 1);
            if (offset >= text.Length)
            {
                int last = starts.Length - 1;
                return (last + 1, Math.Min(offset - starts[last] + 1, lengths[last] + 1));
            }
            return StartPosition(offset);
        }

        internal readonly record struct GrepMatch(int Line, int Column, int EndLine, int EndColumn, string Text);
    }
}
