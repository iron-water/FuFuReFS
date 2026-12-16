namespace FuFuReFS.Store;

/// <summary>Role of one line in a file diff.</summary>
public enum FileDiffChange
{
    /// <summary>The line is present at the same position of every proven common line run.</summary>
    Equal = 0,
    /// <summary>The line exists only in the newer generation.</summary>
    Added = 1,
    /// <summary>The line exists only in the older generation.</summary>
    Removed = 2
}

/// <summary>One line of a file diff. Line numbers are one-based; a missing number means the line does not
/// exist on that side.</summary>
public sealed record FileDiffLine(int? FromLine, int? ToLine, string Text, FileDiffChange Change);

/// <summary>Result of comparing one path between two generations.</summary>
public enum FileDiffStatus
{
    /// <summary>Both versions were readable text and were compared.</summary>
    Ok = 0,
    /// <summary>A generation manifest is gone; the request cannot be answered.</summary>
    Missing = 1,
    /// <summary>The path holds a directory or a link on one side.</summary>
    NotRegularFile = 2,
    /// <summary>A payload needed for the comparison is no longer retained, or one of the generations is
    /// marked reclaimed.</summary>
    ContentUnavailable = 3,
    /// <summary>A payload is binary, contains NUL or is not valid UTF-8.</summary>
    NotText = 4,
    /// <summary>A payload exceeds <see cref="FileDiffOptions.MaxBytes"/>.</summary>
    TooLarge = 5,
    /// <summary>A version has more lines than <see cref="FileDiffOptions.MaxLines"/>.</summary>
    TooManyLines = 6,
    /// <summary>The comparison exceeded <see cref="FileDiffOptions.MaxDiffCells"/>.</summary>
    DiffLimit = 7
}

/// <summary>Bounds for one file diff.</summary>
public sealed record FileDiffOptions
{
    /// <summary>Maximum bytes read for one version. Default 8 MiB.</summary>
    public long MaxBytes { get; init; } = 8 << 20;
    /// <summary>Maximum lines one version may contain. Must be positive. Default 50000.</summary>
    public int MaxLines { get; init; } = 50_000;
    /// <summary>Line-comparison work budget in cells. Default 32 million.</summary>
    public long MaxDiffCells { get; init; } = 32_000_000;
    /// <summary>Also return lines that are equal on both sides. Default false.</summary>
    public bool IncludeEqual { get; init; }
}

/// <summary>Line diff of one path between two generations. Newer-only lines are Additions, older-only lines
/// Removals; a path that is absent on one side compares against an empty file.</summary>
public sealed record FileDiffResult
{
    public required GenerationId From { get; init; }
    public required GenerationId To { get; init; }
    public required string Path { get; init; }
    public required FileDiffStatus Status { get; init; }
    public IReadOnlyList<FileDiffLine> Lines { get; init; } = [];
    public string? Note { get; init; }
}

public sealed partial class SnapshotStore
{
    /// <summary>Compare one path between two generations with a line diff. Both sides are read through the
    /// verified replay of their manifests; a path absent on one side compares against an empty file. Only
    /// readable text payloads are compared; every other case returns an explicit status.</summary>
    public FileDiffResult DiffFile(GenerationId from, GenerationId to, string path, FileDiffOptions? options = null,
        CancellationToken ct = default)
    {
        _ = from.Key;
        _ = to.Key;
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLines, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDiffCells);
        string relative = ReFS.CheckedRelative(path);
        using var access = Enter(ct);
        FileDiffResult Outcome(FileDiffStatus status, string? note) => new()
        {
            From = from, To = to, Path = relative, Status = status, Note = note
        };
        var walk = new FileHistoryWalk(this, relative, ct);
        (string[]? Lines, FileDiffStatus? Failure, string? Note) Side(GenerationId id)
        {
            if (!walk.TryVisit(id, out _, out var item)) return (null, FileDiffStatus.Missing, "Generation manifest not found: " + id);
            if (item is null) return ([], null, null);
            if (item.Entry.Kind != EntryKind.File) return (null, FileDiffStatus.NotRegularFile, "The entry is " + item.Entry.Kind + " at " + id + ".");
            if (!VersionAvailable(id, item, ct)) return (null, FileDiffStatus.ContentUnavailable, "The version at " + id + " is marked reclaimed or its payload is no longer retained.");
            var read = TryReadVersionLines(item, options.MaxBytes, options.MaxLines, out var parsed);
            return read switch
            {
                TextRead.TooLarge => (null, FileDiffStatus.TooLarge, "The payload at " + id + " exceeds MaxBytes."),
                TextRead.NotText => (null, FileDiffStatus.NotText, "The payload at " + id + " is binary, contains NUL or is not valid UTF-8."),
                TextRead.TooManyLines => (null, FileDiffStatus.TooManyLines, "The payload at " + id + " has more lines than MaxLines."),
                _ => (parsed, null, null)
            };
        }
        var before = Side(from);
        if (before.Failure is { } beforeFailure) return Outcome(beforeFailure, before.Note);
        var after = Side(to);
        if (after.Failure is { } afterFailure) return Outcome(afterFailure, after.Note);
        string[] fromLines = before.Lines ?? [];
        string[] toLines = after.Lines ?? [];
        long budget = options.MaxDiffCells;
        int[] map;
        try { map = FileLineDiff.Map(toLines, fromLines, ref budget, ct); }
        catch (FileLineDiff.DiffBudgetException) { return Outcome(FileDiffStatus.DiffLimit, "The comparison exceeded MaxDiffCells."); }
        var rows = new List<FileDiffLine>();
        int at = 0;
        for (int i = 0; i < toLines.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (map[i] < 0)
            {
                rows.Add(new FileDiffLine(null, i + 1, toLines[i], FileDiffChange.Added));
                continue;
            }
            int matched = map[i];
            while (at < matched)
            {
                rows.Add(new FileDiffLine(at + 1, null, fromLines[at], FileDiffChange.Removed));
                at++;
            }
            if (options.IncludeEqual) rows.Add(new FileDiffLine(matched + 1, i + 1, toLines[i], FileDiffChange.Equal));
            at = matched + 1;
        }
        while (at < fromLines.Length)
        {
            rows.Add(new FileDiffLine(at + 1, null, fromLines[at], FileDiffChange.Removed));
            at++;
        }
        return new FileDiffResult { From = from, To = to, Path = relative, Status = FileDiffStatus.Ok, Lines = rows.AsReadOnly() };
    }
}
