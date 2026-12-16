using System.Globalization;
using System.Text;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    /// <summary>Export the text changes of one path between two generations as a unified patch. An
    /// explicit non-file, untracked or absent path is rejected instead of silently omitted.</summary>
    public string ExportUnifiedPatch(GenerationId from, GenerationId to, string path,
        UnifiedPatchExportOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= new();
        return ExportUnifiedPatch(from, to, options with { Paths = new[] { path } }, ct);
    }

    /// <summary>Export changed mutable tracked text files between two generations as one multi-file
    /// unified patch. Line text, BOM characters and missing trailing newlines are compared exactly; CR/LF
    /// style alone is preserved rather than treated as a content change. Files that are not strict UTF-8
    /// text, exceed the bounds or changed to/from a non-file entry are rejected explicitly. New and
    /// deleted empty files become headers-only sections.</summary>
    public string ExportUnifiedPatch(GenerationId from, GenerationId to,
        UnifiedPatchExportOptions? options = null, CancellationToken ct = default)
    {
        _ = from.Key;
        _ = to.Key;
        options ??= new();
        ValidateUnifiedPatchExportOptions(options);
        using var access = Enter(ct);
        var before = ReadSnapshot(from, ct);
        var after = ReadSnapshot(to, ct);
        List<string>? explicitPaths = null;
        if (options.Paths != null)
        {
            explicitPaths = [];
            var unique = new HashSet<string>(ReFS.PathComparer);
            foreach (string raw in options.Paths)
            {
                if (raw == null) throw new ArgumentException("Patch path selection cannot contain null.", nameof(options));
                string normalized = ChangePath(raw);
                if (unique.Add(normalized)) explicitPaths.Add(normalized);
            }
            explicitPaths.Sort(StringComparer.Ordinal);
        }
        List<string> candidates;
        if (explicitPaths != null)
        {
            candidates = explicitPaths;
        }
        else
        {
            var names = new HashSet<string>(ReFS.PathComparer);
            foreach (var item in before.Items.Values) names.Add(item.Path);
            foreach (var item in after.Items.Values) names.Add(item.Path);
            candidates = names.ToList();
            candidates.Sort(StringComparer.Ordinal);
        }
        var output = new StringBuilder();
        foreach (string path in candidates)
        {
            ct.ThrowIfCancellationRequested();
            bool explicitRequest = explicitPaths != null;
            var oldItem = before.Items.Get(path);
            var newItem = after.Items.Get(path);
            if (oldItem == null && newItem == null)
            {
                if (explicitRequest) throw new FileNotFoundException("Path is absent in both generations.", path);
                continue;
            }
            bool oldFile = oldItem?.Entry.Kind == EntryKind.File;
            bool newFile = newItem?.Entry.Kind == EntryKind.File;
            if (!oldFile && !newFile)
            {
                if (explicitRequest) throw new NotSupportedException("Path is not a regular file: " + path);
                continue;
            }
            if (oldItem != null && !oldFile && newFile)
                throw new NotSupportedException("Replacing a non-file entry with a file is not supported: " + path);
            if (newItem != null && !newFile && oldFile)
                throw new NotSupportedException("Replacing a file with a non-file entry is not supported: " + path);
            bool oldTracked = oldFile && oldItem!.Policy == EntryPolicy.Track && !oldItem.Entry.SnapshotOnly;
            bool newTracked = newFile && newItem!.Policy == EntryPolicy.Track && !newItem.Entry.SnapshotOnly;
            if ((oldFile && !oldTracked) || (newFile && !newTracked))
            {
                if (explicitRequest) throw new NotSupportedException("Path is not a mutable tracked file: " + path);
                continue;
            }
            if (oldTracked && newTracked && oldItem!.Entry.Length == newItem!.Entry.Length &&
                string.Equals(oldItem.Entry.Sha256, newItem.Entry.Sha256, StringComparison.Ordinal))
                continue;
            var oldLayout = oldFile ? ReadUnifiedExportLayout(from, oldItem!, path, options, ct) : UnifiedPatchText.Layout.Empty;
            var newLayout = newFile ? ReadUnifiedExportLayout(to, newItem!, path, options, ct) : UnifiedPatchText.Layout.Empty;
            var action = !oldFile ? UnifiedPatchAction.Create : !newFile ? UnifiedPatchAction.Delete : UnifiedPatchAction.Modify;
            if (action == UnifiedPatchAction.Modify && EquivalentUnifiedLayouts(oldLayout, newLayout)) continue;
            var hunks = BuildUnifiedExportHunks(oldLayout.Lines, newLayout.Lines, options, ct);
            if (action == UnifiedPatchAction.Modify && hunks.Count == 0) continue;
            string sectionNewLine = ResolveUnifiedExportNewLine(options.NewLine, newLayout, oldLayout);
            WriteUnifiedPatchSection(output, path, action, hunks, sectionNewLine, options.NewLine == UnifiedPatchNewLine.Auto);
        }
        return output.ToString();
    }

    private UnifiedPatchText.Layout ReadUnifiedExportLayout(GenerationId generation, Item item, string path,
        UnifiedPatchExportOptions options, CancellationToken ct)
    {
        if (!VersionAvailable(generation, item, ct))
            throw new InvalidOperationException("The stored content is no longer retained: " + generation + " " + path);
        if (item.Entry.Length > options.MaxBytes)
            throw new NotSupportedException("File exceeds export MaxBytes (" + options.MaxBytes + "): " + path);
        byte[] bytes = ReadPayloadVerified(item);
        return UnifiedPatchText.Decode(bytes, path, options.MaxBytes, options.MaxLines, "Export target");
    }

    private static bool EquivalentUnifiedLayouts(UnifiedPatchText.Layout left, UnifiedPatchText.Layout right)
    {
        if (left.Lines.Length != right.Lines.Length) return false;
        for (int i = 0; i < left.Lines.Length; i++)
        {
            var a = left.Lines[i];
            var b = right.Lines[i];
            if (a.HasNewLine != b.HasNewLine || !string.Equals(a.Text, b.Text, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static List<UnifiedPatchHunk> BuildUnifiedExportHunks(UnifiedPatchText.Line[] oldLines,
        UnifiedPatchText.Line[] newLines, UnifiedPatchExportOptions options, CancellationToken ct)
    {
        var oldKeys = new string[oldLines.Length];
        var newKeys = new string[newLines.Length];
        for (int i = 0; i < oldLines.Length; i++) oldKeys[i] = UnifiedLineKey(oldLines[i]);
        for (int i = 0; i < newLines.Length; i++) newKeys[i] = UnifiedLineKey(newLines[i]);
        long budget = options.MaxDiffCells;
        int[] map;
        try { map = FileLineDiff.Map(newKeys, oldKeys, ref budget, ct); }
        catch (FileLineDiff.DiffBudgetException)
        { throw new NotSupportedException("Unified patch export exceeded MaxDiffCells."); }
        var matches = new List<(int NewIndex, int OldIndex)>();
        for (int i = 0; i < map.Length; i++)
            if (map[i] >= 0) matches.Add((i, map[i]));
        var rows = new List<(UnifiedPatchLineKind Kind, int OldIndex, int NewIndex)>();
        int oldAt = 0, newAt = 0;
        foreach (var (newMatch, oldMatch) in matches)
        {
            ct.ThrowIfCancellationRequested();
            if (oldMatch < oldAt || newMatch < newAt)
                throw new InvalidDataException("Line diff is not monotonic.");
            while (oldAt < oldMatch) rows.Add((UnifiedPatchLineKind.Remove, oldAt++, -1));
            while (newAt < newMatch) rows.Add((UnifiedPatchLineKind.Add, -1, newAt++));
            rows.Add((UnifiedPatchLineKind.Context, oldAt, newAt));
            oldAt++;
            newAt++;
        }
        while (oldAt < oldLines.Length) rows.Add((UnifiedPatchLineKind.Remove, oldAt++, -1));
        while (newAt < newLines.Length) rows.Add((UnifiedPatchLineKind.Add, -1, newAt++));
        if (rows.Count == 0 || rows.All(r => r.Kind == UnifiedPatchLineKind.Context)) return [];
        var ranges = new List<(int Start, int End)>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind == UnifiedPatchLineKind.Context) continue;
            int start = Math.Max(0, i - options.ContextLines);
            int end = Math.Min(rows.Count, i + options.ContextLines + 1);
            if (ranges.Count > 0 && start <= ranges[^1].End)
                ranges[^1] = (ranges[^1].Start, Math.Max(ranges[^1].End, end));
            else
                ranges.Add((start, end));
        }
        var prefixOld = new int[rows.Count + 1];
        var prefixNew = new int[rows.Count + 1];
        for (int i = 0; i < rows.Count; i++)
        {
            prefixOld[i + 1] = prefixOld[i] + (rows[i].Kind != UnifiedPatchLineKind.Add ? 1 : 0);
            prefixNew[i + 1] = prefixNew[i] + (rows[i].Kind != UnifiedPatchLineKind.Remove ? 1 : 0);
        }
        var hunks = new List<UnifiedPatchHunk>(ranges.Count);
        foreach (var (start, end) in ranges)
        {
            ct.ThrowIfCancellationRequested();
            int oldBefore = prefixOld[start], newBefore = prefixNew[start];
            int oldCount = prefixOld[end] - oldBefore;
            int newCount = prefixNew[end] - newBefore;
            int oldStart = oldCount == 0 ? oldBefore : oldBefore + 1;
            int newStart = newCount == 0 ? newBefore : newBefore + 1;
            var lines = new List<UnifiedPatchLine>(end - start);
            for (int i = start; i < end; i++)
            {
                var row = rows[i];
                if (row.Kind == UnifiedPatchLineKind.Add)
                {
                    var line = newLines[row.NewIndex];
                    lines.Add(new UnifiedPatchLine(UnifiedPatchLineKind.Add, line.Text, !line.HasNewLine, line.Terminator));
                }
                else if (row.Kind == UnifiedPatchLineKind.Remove)
                {
                    var line = oldLines[row.OldIndex];
                    lines.Add(new UnifiedPatchLine(UnifiedPatchLineKind.Remove, line.Text, !line.HasNewLine, line.Terminator));
                }
                else
                {
                    var line = oldLines[row.OldIndex];
                    lines.Add(new UnifiedPatchLine(UnifiedPatchLineKind.Context, line.Text, !line.HasNewLine, line.Terminator));
                }
            }
            hunks.Add(new UnifiedPatchHunk(oldStart, oldCount, newStart, newCount, lines.AsReadOnly()));
        }
        return hunks;
    }

    private static string UnifiedLineKey(UnifiedPatchText.Line line) =>
        line.HasNewLine ? line.Text : line.Text + "\0";

    private static string ResolveUnifiedExportNewLine(UnifiedPatchNewLine mode, UnifiedPatchText.Layout newLayout,
        UnifiedPatchText.Layout oldLayout)
    {
        switch (mode)
        {
            case UnifiedPatchNewLine.Lf: return "\n";
            case UnifiedPatchNewLine.CrLf: return "\r\n";
            case UnifiedPatchNewLine.Cr: return "\r";
            case UnifiedPatchNewLine.Auto:
                if (newLayout.DominantNewLine.Length != 0) return newLayout.DominantNewLine;
                if (oldLayout.DominantNewLine.Length != 0) return oldLayout.DominantNewLine;
                return "\n";
            default:
                throw new ArgumentOutOfRangeException(nameof(mode), "Unknown newline mode.");
        }
    }

    private static void WriteUnifiedPatchSection(StringBuilder output, string path, UnifiedPatchAction action,
        IReadOnlyList<UnifiedPatchHunk> hunks, string sectionNewLine, bool preserveLineTerminators)
    {
        string patchPath = ToUnifiedPatchPath(path);
        output.Append(action == UnifiedPatchAction.Create ? "--- /dev/null" : "--- a/" + patchPath).Append(sectionNewLine);
        output.Append(action == UnifiedPatchAction.Delete ? "+++ /dev/null" : "+++ b/" + patchPath).Append(sectionNewLine);
        foreach (var hunk in hunks)
        {
            output.Append("@@ -").Append(FormatUnifiedRange(hunk.OldStart, hunk.OldCount))
                .Append(" +").Append(FormatUnifiedRange(hunk.NewStart, hunk.NewCount))
                .Append(" @@").Append(sectionNewLine);
            foreach (var line in hunk.Lines)
            {
                output.Append(line.Kind switch
                {
                    UnifiedPatchLineKind.Context => ' ',
                    UnifiedPatchLineKind.Add => '+',
                    UnifiedPatchLineKind.Remove => '-',
                    _ => throw new InvalidDataException("Unsupported exported patch line kind: " + line.Kind)
                }).Append(line.Text);
                if (line.NoNewline)
                    output.Append(sectionNewLine).Append("\\ No newline at end of file").Append(sectionNewLine);
                else if (preserveLineTerminators && line.TransportNewLine.Length != 0)
                    output.Append(line.TransportNewLine);
                else
                    output.Append(sectionNewLine);
            }
        }
    }

    private static string FormatUnifiedRange(int start, int count) => count == 1
        ? start.ToString(CultureInfo.InvariantCulture)
        : start.ToString(CultureInfo.InvariantCulture) + "," + count.ToString(CultureInfo.InvariantCulture);

    private static string ToUnifiedPatchPath(string path)
    {
        string patchPath = Path.DirectorySeparatorChar == '/' ? path : path.Replace(Path.DirectorySeparatorChar, '/');
        if (patchPath.Length == 0 || !string.Equals(patchPath, patchPath.Trim(), StringComparison.Ordinal))
            throw new NotSupportedException("Path cannot be represented in a unified patch: " + path);
        foreach (char c in patchPath)
            if (UnifiedPatch.IsInvalidPathCharacter(c))
                throw new NotSupportedException("Path cannot be represented in a unified patch: " + path);
        return patchPath;
    }

    private static void ValidateUnifiedPatchExportOptions(UnifiedPatchExportOptions options)
    {
        if (!Enum.IsDefined(options.NewLine))
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown newline mode.");
        ArgumentOutOfRangeException.ThrowIfNegative(options.ContextLines);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLines, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDiffCells);
    }
}
