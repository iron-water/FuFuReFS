using System.Globalization;
using System.Text;

namespace FuFuReFS.Store;

/// <summary>Strict parser for multi-file unified diffs. Only plain sections (<c>--- a/path</c>,
/// <c>+++ b/path</c>, hunks and the no-newline marker) are accepted. Path traversal, absolute or
/// non-portable names, renames, copies, mode changes, binary patches and unknown metadata lines are
/// rejected explicitly instead of being ignored. Empty patch text parses to an empty document.</summary>
public static class UnifiedPatch
{
    private const string NoNewlineMarker = "\\ No newline at end of file";

    private static readonly string[] UnsupportedPrefixes =
    [
        "diff ", "index ", "new file mode ", "deleted file mode ", "old mode ", "new mode ",
        "rename from ", "rename to ", "copy from ", "copy to ", "similarity index ", "dissimilarity index ",
        "Binary files ", "GIT binary patch", "literal ", "delta ", "Subproject commit", "*** "
    ];

    private readonly record struct SourceLine(string Text, string Terminator, int Number);

    private struct NewLineTally
    {
        private int crlf, lf, cr;
        internal void Add(string terminator)
        {
            if (terminator == "\r\n") crlf++;
            else if (terminator == "\n") lf++;
            else if (terminator == "\r") cr++;
        }
        internal readonly string Dominant()
        {
            if (crlf == 0 && lf == 0 && cr == 0) return "";
            if (crlf >= lf && crlf >= cr) return "\r\n";
            return lf >= cr ? "\n" : "\r";
        }
    }

    /// <summary>Read UTF-8 patch bytes from the current input position to EOF. The input stream is not
    /// owned or disposed. More than <see cref="UnifiedPatchParseOptions.MaxBytes"/> fails before the
    /// oversized buffer is retained.</summary>
    public static UnifiedPatchDocument Parse(Stream input, UnifiedPatchParseOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        options ??= new();
        ValidateParseOptions(options);
        ct.ThrowIfCancellationRequested();
        using var buffer = new MemoryStream();
        var chunk = new byte[64 << 10];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int read = input.Read(chunk, 0, chunk.Length);
            if (read == 0) break;
            if (read > options.MaxBytes - buffer.Length)
                throw new NotSupportedException("Unified patch exceeds MaxBytes.");
            buffer.Write(chunk, 0, read);
        }
        return Parse(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), options, ct);
    }

    /// <summary>Parse unified patch text. A single leading U+FEFF is treated as the patch file's own
    /// transport BOM and skipped; a BOM that belongs to target content stays inside hunk line text.</summary>
    public static UnifiedPatchDocument Parse(string patch, UnifiedPatchParseOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        options ??= new();
        ValidateParseOptions(options);
        ct.ThrowIfCancellationRequested();
        int bytes;
        try { bytes = SnapshotStore.StrictUtf8.GetByteCount(patch); }
        catch (EncoderFallbackException e) { throw new InvalidDataException("Unified patch text is not valid UTF-8.", e); }
        if (bytes > options.MaxBytes) throw new NotSupportedException("Unified patch exceeds MaxBytes.");
        if (patch.Contains('\0')) throw new InvalidDataException("Unified patch contains NUL.");
        ReadOnlySpan<char> span = patch;
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];
        return ParseText(span.ToString(), options, ct);
    }

    /// <summary>Parse UTF-8 unified patch bytes. A leading UTF-8 BOM is treated as the patch file's own
    /// transport BOM and skipped. Invalid UTF-8, NUL and unsupported syntax are rejected.</summary>
    public static UnifiedPatchDocument Parse(ReadOnlySpan<byte> utf8, UnifiedPatchParseOptions? options = null, CancellationToken ct = default)
    {
        options ??= new();
        ValidateParseOptions(options);
        ct.ThrowIfCancellationRequested();
        if (utf8.Length > options.MaxBytes) throw new NotSupportedException("Unified patch exceeds MaxBytes.");
        if (utf8.Contains((byte)0)) throw new InvalidDataException("Unified patch contains NUL.");
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) utf8 = utf8[3..];
        string text;
        try { text = SnapshotStore.StrictUtf8.GetString(utf8); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Unified patch bytes are not valid UTF-8.", e); }
        return ParseText(text, options, ct);
    }

    internal static bool IsInvalidPathCharacter(char c) =>
        c < 0x20 || c == 0x7F || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';

    internal static string NormalizePatchPath(string raw, int lineNumber)
    {
        if (raw.Length == 0 || !string.Equals(raw, raw.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Invalid unified patch path at line " + lineNumber + ".");
        foreach (char c in raw)
            if (IsInvalidPathCharacter(c))
                throw new ArgumentException("Invalid unified patch path at line " + lineNumber + ".");
        string normalized = raw.Replace('/', Path.DirectorySeparatorChar);
        try { normalized = SnapshotStore.ChangePath(normalized); }
        catch (ArgumentException e)
        { throw new ArgumentException("Invalid unified patch path at line " + lineNumber + ": " + raw, e); }
        return normalized;
    }

    private static void ValidateParseOptions(UnifiedPatchParseOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxFiles);
    }

    private static UnifiedPatchDocument ParseText(string text, UnifiedPatchParseOptions options, CancellationToken ct)
    {
        var lines = SplitLines(text);
        if (lines.Count == 0) return new UnifiedPatchDocument(Array.Empty<UnifiedPatchFile>());
        var files = new List<UnifiedPatchFile>();
        var seen = new HashSet<string>(ReFS.PathComparer);
        int at = 0;
        while (at < lines.Count)
        {
            ct.ThrowIfCancellationRequested();
            var header = lines[at];
            if (!header.Text.StartsWith("--- ", StringComparison.Ordinal)) throw UnexpectedLine(header);
            if (files.Count >= options.MaxFiles)
                throw new NotSupportedException("Unified patch exceeds MaxFiles.");
            files.Add(ParseFile(lines, ref at, header, seen, ct));
        }
        return new UnifiedPatchDocument(files.AsReadOnly());
    }

    private static UnifiedPatchFile ParseFile(List<SourceLine> lines, ref int at, SourceLine oldHeader,
        HashSet<string> seen, CancellationToken ct)
    {
        var tally = new NewLineTally();
        tally.Add(oldHeader.Terminator);
        at++;
        var (oldNull, oldPath) = ParseHeaderSide(oldHeader, 4, "a/");
        if (at >= lines.Count)
            throw new InvalidDataException("Missing +++ header after line " + oldHeader.Number + ".");
        var newHeader = lines[at];
        if (!newHeader.Text.StartsWith("+++ ", StringComparison.Ordinal))
        {
            if (IsUnsupported(newHeader.Text)) throw Unsupported(newHeader);
            throw new InvalidDataException("Expected +++ header at line " + newHeader.Number + ".");
        }
        tally.Add(newHeader.Terminator);
        var (newNull, newPath) = ParseHeaderSide(newHeader, 4, "b/");
        at++;
        if (oldNull && newNull)
            throw new InvalidDataException("A file section cannot use /dev/null on both sides (line " + oldHeader.Number + ").");
        if (!oldNull && !newNull && !string.Equals(oldPath, newPath, StringComparison.Ordinal))
            throw new NotSupportedException("Renames and copies are not supported: " + oldPath + " -> " + newPath + ".");
        string path = (oldNull ? newPath : oldPath)!;
        if (!seen.Add(path)) throw new InvalidDataException("Duplicate unified patch file section: " + path);
        var action = oldNull ? UnifiedPatchAction.Create : newNull ? UnifiedPatchAction.Delete : UnifiedPatchAction.Modify;
        var hunks = new List<UnifiedPatchHunk>();
        int nextOld = 0, nextNew = 0;
        bool oldEnded = false, newEnded = false;
        while (at < lines.Count)
        {
            ct.ThrowIfCancellationRequested();
            var line = lines[at];
            if (line.Text.StartsWith("--- ", StringComparison.Ordinal)) break;
            if (line.Text.StartsWith("+++ ", StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected +++ header at line " + line.Number + ".");
            if (!line.Text.StartsWith("@@", StringComparison.Ordinal)) throw UnexpectedLine(line);
            var (oldStart, oldCount, newStart, newCount) = ParseHunkHeader(line);
            tally.Add(line.Terminator);
            at++;
            var hunkLines = new List<UnifiedPatchLine>();
            int oldRemaining = oldCount, newRemaining = newCount;
            bool lastWasMarker = false;
            while (oldRemaining > 0 || newRemaining > 0)
            {
                if (at >= lines.Count)
                    throw new InvalidDataException("Truncated hunk at line " + line.Number + ".");
                var body = lines[at];
                string bodyText = body.Text;
                if (bodyText.Length == 0)
                    throw new InvalidDataException("Blank line inside hunk at line " + body.Number + ".");
                if (bodyText[0] == '\\')
                {
                    if (!string.Equals(bodyText, NoNewlineMarker, StringComparison.Ordinal))
                        throw new NotSupportedException("Unsupported unified patch marker at line " + body.Number + ": " + Describe(bodyText));
                    if (hunkLines.Count == 0 || lastWasMarker)
                        throw new InvalidDataException("Misplaced no-newline marker at line " + body.Number + ".");
                    hunkLines[^1] = hunkLines[^1].WithNoNewline();
                    MarkEnded(hunkLines[^1], ref oldEnded, ref newEnded);
                    tally.Add(body.Terminator);
                    lastWasMarker = true;
                    at++;
                    continue;
                }
                UnifiedPatchLineKind kind;
                switch (bodyText[0])
                {
                    case ' ':
                        if (oldRemaining <= 0 || newRemaining <= 0) throw HunkMismatch(body);
                        kind = UnifiedPatchLineKind.Context;
                        oldRemaining--;
                        newRemaining--;
                        break;
                    case '-':
                        if (oldRemaining <= 0) throw HunkMismatch(body);
                        kind = UnifiedPatchLineKind.Remove;
                        oldRemaining--;
                        break;
                    case '+':
                        if (newRemaining <= 0) throw HunkMismatch(body);
                        kind = UnifiedPatchLineKind.Add;
                        newRemaining--;
                        break;
                    default:
                        throw new InvalidDataException("Invalid hunk line at line " + body.Number + ": " + Describe(bodyText));
                }
                if (kind != UnifiedPatchLineKind.Add && oldEnded)
                    throw new InvalidDataException("Line after old-side end-of-file marker at line " + body.Number + ".");
                if (kind != UnifiedPatchLineKind.Remove && newEnded)
                    throw new InvalidDataException("Line after new-side end-of-file marker at line " + body.Number + ".");
                lastWasMarker = false;
                hunkLines.Add(new UnifiedPatchLine(kind, bodyText[1..], false, body.Terminator));
                tally.Add(body.Terminator);
                at++;
            }
            if (at < lines.Count && lines[at].Text.StartsWith("\\", StringComparison.Ordinal))
            {
                var marker = lines[at];
                if (!string.Equals(marker.Text, NoNewlineMarker, StringComparison.Ordinal))
                    throw new NotSupportedException("Unsupported unified patch marker at line " + marker.Number + ": " + Describe(marker.Text));
                if (hunkLines.Count == 0 || hunkLines[^1].NoNewline || lastWasMarker)
                    throw new InvalidDataException("Misplaced no-newline marker at line " + marker.Number + ".");
                hunkLines[^1] = hunkLines[^1].WithNoNewline();
                MarkEnded(hunkLines[^1], ref oldEnded, ref newEnded);
                tally.Add(marker.Terminator);
                at++;
                if (at < lines.Count && lines[at].Text.StartsWith("\\", StringComparison.Ordinal))
                    throw new InvalidDataException("Duplicate no-newline marker at line " + lines[at].Number + ".");
            }
            int actualOld = 0, actualNew = 0;
            foreach (var item in hunkLines)
            {
                if (item.Kind != UnifiedPatchLineKind.Add) actualOld++;
                if (item.Kind != UnifiedPatchLineKind.Remove) actualNew++;
            }
            if (actualOld != oldCount || actualNew != newCount)
                throw new InvalidDataException("Hunk line counts do not match the header at line " + line.Number + ".");
            if (action == UnifiedPatchAction.Create)
            {
                if (oldCount != 0 || oldStart != 0 || hunkLines.Any(l => l.Kind != UnifiedPatchLineKind.Add))
                    throw new InvalidDataException("Create sections accept only additions with an empty old range: " + path);
            }
            else if (action == UnifiedPatchAction.Delete)
            {
                if (newCount != 0 || newStart != 0 || hunkLines.Any(l => l.Kind != UnifiedPatchLineKind.Remove))
                    throw new InvalidDataException("Delete sections accept only removals with an empty new range: " + path);
            }
            int oldIndex = oldCount == 0 ? oldStart : oldStart - 1;
            int newIndex = newCount == 0 ? newStart : newStart - 1;
            if (action == UnifiedPatchAction.Create)
            {
                if (newIndex != nextNew)
                    throw new InvalidDataException("Create hunks must cover contiguous new lines without gaps: " + path);
            }
            else if (action == UnifiedPatchAction.Delete)
            {
                if (oldIndex != nextOld)
                    throw new InvalidDataException("Delete hunks must cover contiguous old lines without gaps: " + path);
            }
            else if (oldIndex < nextOld || newIndex < nextNew || oldIndex - nextOld != newIndex - nextNew)
            {
                throw new InvalidDataException("Hunks overlap or disagree with their line ranges: " + path);
            }
            if (oldIndex > int.MaxValue - oldCount || newIndex > int.MaxValue - newCount)
                throw new InvalidDataException("Hunk line range overflows at line " + line.Number + ".");
            nextOld = oldIndex + oldCount;
            nextNew = newIndex + newCount;
            hunks.Add(new UnifiedPatchHunk(oldStart, oldCount, newStart, newCount, hunkLines.AsReadOnly()));
        }
        if (action == UnifiedPatchAction.Modify && hunks.Count == 0)
            throw new InvalidDataException("A modify section requires at least one hunk: " + path);
        return new UnifiedPatchFile(path, action, hunks.AsReadOnly(), tally.Dominant());
    }

    private static (bool IsNull, string? Path) ParseHeaderSide(SourceLine line, int prefixLength, string sidePrefix)
    {
        string rest = line.Text[prefixLength..];
        if (string.Equals(rest, "/dev/null", StringComparison.Ordinal)) return (true, null);
        if (!rest.StartsWith(sidePrefix, StringComparison.Ordinal))
            throw new NotSupportedException("Only " + sidePrefix + " prefixed paths or /dev/null are supported at line " +
                line.Number + ": " + Describe(line.Text));
        string raw = rest[sidePrefix.Length..];
        if (raw.Length == 0) throw new InvalidDataException("Empty unified patch path at line " + line.Number + ".");
        return (false, NormalizePatchPath(raw, line.Number));
    }

    private static (int OldStart, int OldCount, int NewStart, int NewCount) ParseHunkHeader(SourceLine line)
    {
        string text = line.Text;
        if (text.StartsWith("@@@", StringComparison.Ordinal))
            throw new NotSupportedException("Combined diff hunks are not supported at line " + line.Number + ".");
        if (!text.StartsWith("@@ -", StringComparison.Ordinal))
            throw new InvalidDataException("Malformed hunk header at line " + line.Number + ": " + Describe(text));
        int pos = 4;
        int oldStart = ReadHunkNumber(text, ref pos, line);
        int oldCount = 1;
        if (pos < text.Length && text[pos] == ',')
        {
            pos++;
            oldCount = ReadHunkNumber(text, ref pos, line);
        }
        if (pos >= text.Length || text[pos] != ' ') throw InvalidHunkHeader(line);
        pos++;
        if (pos >= text.Length || text[pos] != '+') throw InvalidHunkHeader(line);
        pos++;
        int newStart = ReadHunkNumber(text, ref pos, line);
        int newCount = 1;
        if (pos < text.Length && text[pos] == ',')
        {
            pos++;
            newCount = ReadHunkNumber(text, ref pos, line);
        }
        if (pos >= text.Length || text[pos] != ' ') throw InvalidHunkHeader(line);
        pos++;
        if (pos + 1 >= text.Length || text[pos] != '@' || text[pos + 1] != '@') throw InvalidHunkHeader(line);
        pos += 2;
        if (pos != text.Length)
            throw new NotSupportedException("Hunk section headings are not supported at line " + line.Number + ".");
        if (oldCount > 0 && oldStart < 1) throw InvalidHunkHeader(line);
        if (newCount > 0 && newStart < 1) throw InvalidHunkHeader(line);
        if (oldCount == 0 && newCount == 0)
            throw new InvalidDataException("Empty hunks are not supported at line " + line.Number + ".");
        return (oldStart, oldCount, newStart, newCount);
    }

    private static int ReadHunkNumber(string text, ref int pos, SourceLine line)
    {
        int start = pos;
        while (pos < text.Length && text[pos] is >= '0' and <= '9') pos++;
        if (pos == start) throw InvalidHunkHeader(line);
        if (!int.TryParse(text.AsSpan(start, pos - start), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new InvalidDataException("Hunk line number is out of range at line " + line.Number + ".");
        return value;
    }

    private static void MarkEnded(UnifiedPatchLine previous, ref bool oldEnded, ref bool newEnded)
    {
        if (previous.Kind != UnifiedPatchLineKind.Add) oldEnded = true;
        if (previous.Kind != UnifiedPatchLineKind.Remove) newEnded = true;
    }

    private static List<SourceLine> SplitLines(string text)
    {
        var lines = new List<SourceLine>();
        int start = 0, number = 1;
        for (int at = 0; at < text.Length;)
        {
            char c = text[at];
            if (c is not ('\r' or '\n'))
            {
                at++;
                continue;
            }
            int end = at;
            string terminator;
            if (c == '\r' && at + 1 < text.Length && text[at + 1] == '\n')
            {
                terminator = "\r\n";
                at += 2;
            }
            else
            {
                terminator = c == '\r' ? "\r" : "\n";
                at++;
            }
            lines.Add(new SourceLine(text[start..end], terminator, number++));
            start = at;
        }
        if (start < text.Length) lines.Add(new SourceLine(text[start..], "", number));
        return lines;
    }

    private static Exception Unsupported(SourceLine line) =>
        new NotSupportedException("Unsupported unified patch syntax at line " + line.Number + ": " + Describe(line.Text));

    private static Exception UnexpectedLine(SourceLine line)
    {
        if (IsUnsupported(line.Text)) return Unsupported(line);
        if (line.Text.Length == 0)
            return new InvalidDataException("Blank line outside a hunk at line " + line.Number + ".");
        return new InvalidDataException("Unexpected unified patch line at line " + line.Number + ": " + Describe(line.Text));
    }

    private static Exception HunkMismatch(SourceLine line) =>
        new InvalidDataException("Hunk line count mismatch at line " + line.Number + ".");

    private static Exception InvalidHunkHeader(SourceLine line) =>
        new InvalidDataException("Malformed hunk header at line " + line.Number + ": " + Describe(line.Text));

    private static bool IsUnsupported(string text)
    {
        foreach (string prefix in UnsupportedPrefixes)
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string Describe(string text)
    {
        if (text.Length == 0) return "<blank>";
        return text.Length <= 80 ? text : text[..80] + "...";
    }
}
