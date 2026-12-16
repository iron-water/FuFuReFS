using System.Text;

namespace FuFuReFS.Store;

public sealed partial class MergeRules
{
    /// <summary>A new opt-in rule set. Binary files, ambiguous overlaps and exhausted budgets remain conflicts.</summary>
    public static MergeRules AutoText => new MergeRules { ContentMerger = TextMerge.Merge }.Add("**", MergeStrategy.ContentMerge);
}

/// <summary>One overlapping region, in one-based base line coordinates. Zero removed lines denotes an insertion.</summary>
public sealed record TextConflict(int StartLine, int RemovedLines, string Baseline, string Ours, string Theirs);
public sealed record TextMergePreview(string Text, bool HasBom, IReadOnlyList<TextConflict> Conflicts);

/// <summary>Bounded three-way line merge. Line terminators are part of each line. Conflict markers are for
/// previews only: the merge callback writes no bytes until the entire output is conflict-free.</summary>
public static class TextMerge
{
    private const int Limit = 8 << 20;
    private sealed record Edit(int Start, int End, string Text, bool Left);

    public static MergeOutput Merge(MergeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Base == null) return MergeOutput.Conflict; // independent additions
        TextMergePreview preview;
        try { preview = Preview(input.Base, input.Ours, input.Theirs, input.CancellationToken); }
        catch (InvalidDataException) { return MergeOutput.Conflict; }
        if (preview.Conflicts.Count != 0) return MergeOutput.Conflict;
        input.CancellationToken.ThrowIfCancellationRequested();
        if (preview.HasBom) input.Output.Write(Encoding.UTF8.Preamble);
        input.Output.Write(SnapshotStore.StrictUtf8.GetBytes(preview.Text));
        return MergeOutput.Written;
    }

    /// <summary>Read up to 8 MiB and 50,000 lines per version. Invalid UTF-8, NUL or exhausted work budget
    /// raises InvalidDataException. Inputs remain open and are consumed from the current position.</summary>
    public static TextMergePreview Preview(Stream baseline, Stream ours, Stream theirs, CancellationToken ct = default)
    {
        var (original, baseBom) = Read(baseline, ct);
        var (left, oursBom) = Read(ours, ct);
        var (right, theirsBom) = Read(theirs, ct);
        bool bom = baseBom == oursBom ? theirsBom : oursBom;
        var changes = new List<Edit>();
        long budget = 32_000_000;
        try { Add(left, true); Add(right, false); }
        catch (FileLineDiff.DiffBudgetException e) { throw new InvalidDataException("Text merge work budget exceeded.", e); }
        changes.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : x.End.CompareTo(y.End));
        var text = new StringBuilder();
        var conflicts = new List<TextConflict>();
        int position = 0;
        for (int i = 0; i < changes.Count;)
        {
            ct.ThrowIfCancellationRequested();
            int start = changes[i].Start, end = changes[i].End, first = i++;
            // Grow a connected component of overlapping edits. Edits to adjacent lines are independent.
            while (i < changes.Count && (changes[i].Start < end || changes[i].Start == start && end == start && changes[i].End == start))
                end = Math.Max(end, changes[i++].End);
            Append(text, position, start);
            position = end;
            if (first + 1 == i) { text.Append(changes[first].Text); continue; }
            string a = Render(true), b = Render(false);
            if (a == b) text.Append(a);
            else
            {
                var before = new StringBuilder();
                Append(before, start, end);
                conflicts.Add(new(start + 1, end - start, before.ToString(), a, b));
                Marker("<<<<<<< ours");
                text.Append(a);
                Marker("||||||| base");
                text.Append(before);
                Marker("=======");
                text.Append(b);
                Marker(">>>>>>> theirs");
            }
            string Render(bool mine)
            {
                int at = start;
                var result = new StringBuilder();
                for (int k = first; k < i; k++)
                {
                    var e = changes[k];
                    if (e.Left != mine) continue;
                    Append(result, at, e.Start);
                    result.Append(e.Text);
                    at = e.End;
                }
                Append(result, at, end);
                return result.ToString();
            }
        }
        Append(text, position, original.Length);
        return new(text.ToString(), bom, conflicts.AsReadOnly());

        void Marker(string label)
        {
            if (text.Length > 0 && text[^1] is not ('\r' or '\n')) text.Append('\n');
            text.Append(label).Append('\n');
        }
        void Append(StringBuilder builder, int from, int to)
        {
            for (int j = from; j < to; j++) builder.Append(original[j]);
        }
        void Add(string[] side, bool mine)
        {
            var map = FileLineDiff.Map(side, original, ref budget, ct);
            int from = 0, next = 0;
            for (int i = 0; i <= map.Length; i++)
            {
                int matched = i == map.Length ? original.Length : map[i];
                if (matched < 0) continue;
                if (matched != from || i != next)
                    changes.Add(new(from, matched, string.Concat(side.AsSpan(next, i - next)), mine));
                from = matched + 1;
                next = i + 1;
            }
        }
    }

    private static (string[] Lines, bool Bom) Read(Stream input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var buffer = new MemoryStream();
        var block = new byte[65536];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = input.Read(block);
            if (n == 0) break;
            if (n > Limit - buffer.Length || block.AsSpan(0, n).Contains((byte)0)) throw new InvalidDataException("Non-text or oversized file.");
            buffer.Write(block, 0, n);
        }
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        bool bom = bytes.StartsWith(Encoding.UTF8.Preamble);
        string text;
        try { text = SnapshotStore.StrictUtf8.GetString(bom ? bytes[3..] : bytes); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8.", e); }
        var lines = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            if (lines.Count == 50_000) throw new InvalidDataException("Text merge line budget exceeded.");
            int first = i;
            int size = text.AsSpan(i).IndexOfAny('\r', '\n');
            i = size < 0 ? text.Length : i + size + 1;
            if (i < text.Length && text[i - 1] == '\r' && text[i] == '\n') i++;
            lines.Add(text[first..i]);
        }
        return ([.. lines], bom);
    }
}
