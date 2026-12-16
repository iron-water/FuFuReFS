using System.Text;

namespace FuFuReFS.Store;

/// <summary>Lossless strict-UTF-8 text line model shared by patch validation and export. Terminators are
/// kept apart from line text; a UTF-8 BOM stays as U+FEFF at the start of the first line so it is matched
/// and written back exactly like any other character. Only strict UTF-8 without NUL is accepted.</summary>
internal static class UnifiedPatchText
{
    internal readonly record struct Line(string Text, string Terminator)
    {
        internal bool HasNewLine => Terminator.Length != 0;
    }

    internal sealed record Layout(Line[] Lines, string DominantNewLine)
    {
        internal static readonly Layout Empty = new([], "");
    }

    internal static Layout Decode(byte[] bytes, string path, long maxBytes, int maxLines, string purpose)
    {
        if (bytes.LongLength > maxBytes)
            throw new NotSupportedException($"{purpose} exceeds the byte limit ({maxBytes}): {path}");
        if (bytes.AsSpan().Contains((byte)0))
            throw new NotSupportedException($"{purpose} is not strict UTF-8 text without NUL: {path}");
        string text;
        try { text = SnapshotStore.StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException e)
        { throw new NotSupportedException($"{purpose} is not valid UTF-8 text: {path}", e); }
        var lines = new List<Line>();
        int crlf = 0, lf = 0, cr = 0;
        int start = 0;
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
                crlf++;
                at += 2;
            }
            else if (c == '\r')
            {
                terminator = "\r";
                cr++;
                at++;
            }
            else
            {
                terminator = "\n";
                lf++;
                at++;
            }
            lines.Add(new Line(text[start..end], terminator));
            if (lines.Count > maxLines)
                throw new NotSupportedException($"{purpose} exceeds the line limit ({maxLines}): {path}");
            start = at;
        }
        if (start < text.Length)
        {
            if (lines.Count >= maxLines)
                throw new NotSupportedException($"{purpose} exceeds the line limit ({maxLines}): {path}");
            lines.Add(new Line(text[start..], ""));
        }
        return new Layout(lines.ToArray(), Dominant(crlf, lf, cr));
    }

    internal static byte[] Encode(IReadOnlyList<Line> lines, string path, long maxBytes, int maxLines, string purpose)
    {
        if (lines.Count > maxLines)
            throw new NotSupportedException($"{purpose} exceeds the line limit ({maxLines}): {path}");
        long length = 0;
        var counts = new int[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            int count;
            try { count = SnapshotStore.StrictUtf8.GetByteCount(lines[i].Text); }
            catch (EncoderFallbackException e)
            { throw new InvalidDataException($"{purpose} contains an invalid UTF-16 string: {path}", e); }
            counts[i] = count;
            length += count + lines[i].Terminator.Length;
            if (length > maxBytes)
                throw new NotSupportedException($"{purpose} exceeds the byte limit ({maxBytes}): {path}");
        }
        if (length > int.MaxValue)
            throw new NotSupportedException($"{purpose} exceeds the addressable size: {path}");
        var bytes = new byte[(int)length];
        int offset = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            if (counts[i] != 0)
                offset += SnapshotStore.StrictUtf8.GetBytes(lines[i].Text, 0, lines[i].Text.Length, bytes, offset);
            foreach (char c in lines[i].Terminator) bytes[offset++] = (byte)c;
        }
        return bytes;
    }

    internal static string Dominant(IReadOnlyList<Line> lines)
    {
        int crlf = 0, lf = 0, cr = 0;
        foreach (var line in lines)
        {
            if (line.Terminator == "\r\n") crlf++;
            else if (line.Terminator == "\n") lf++;
            else if (line.Terminator == "\r") cr++;
        }
        return Dominant(crlf, lf, cr);
    }

    internal static string Dominant(int crlf, int lf, int cr)
    {
        if (crlf == 0 && lf == 0 && cr == 0) return "";
        if (crlf >= lf && crlf >= cr) return "\r\n";
        return lf >= cr ? "\n" : "\r";
    }
}
