namespace FuFuReFS.Store;

/// <summary>Which tree a query reads: the last observed committed generation, or the materialized execution
/// directory while one is open.</summary>
public enum WorkspaceQuerySource
{
    Logical,
    Execution
}

/// <summary>The observation one page was computed from. A cursor continues only against an identical snapshot,
/// so pages from different generations, branches or live directories are never mixed. Stamp is the manifest root
/// hash: names, kinds, lengths, write times and, when the manifest carries hashes, content digests.</summary>
public sealed record WorkspaceQuerySnapshot(GenerationId Generation, string Branch, WorkspaceQuerySource Source, string Stamp,
    bool HasContentHashes)
{
    /// <summary>True when this observation reads the live execution directory instead of a committed generation.</summary>
    public bool IsLive => Source == WorkspaceQuerySource.Execution;
}

/// <summary>Continuation of ListDirectoryPage. After is the last returned entry; Parameters binds directory and page size.</summary>
public sealed record WorkspaceDirectoryCursor(WorkspaceQuerySnapshot Snapshot, string Parameters, string Directory, int PageSize,
    string After);

/// <summary>Continuation of GlobPage. After is the last returned entry; Request repeats the rules the cursor was created with.</summary>
public sealed record WorkspaceGlobCursor(WorkspaceQuerySnapshot Snapshot, string Parameters, WorkspaceGlobRequest Request, string After);

/// <summary>Continuation of Grep. After is the candidate file to resume and Line the one-based line to resume at;
/// Request repeats every parameter the cursor was created with.</summary>
public sealed record WorkspaceGrepCursor(WorkspaceQuerySnapshot Snapshot, string Parameters, WorkspaceGrepRequest Request,
    string After, int Line);

/// <summary>Continuation of ReadLines. NextByteOffset is the absolute stream offset of NextLine.</summary>
public sealed record WorkspaceLineCursor(WorkspaceQuerySnapshot Snapshot, string Parameters, string Path, int NextLine,
    long NextByteOffset, int MaxLines, int MaxBytes);

/// <summary>Selection rules for GlobPage. Patterns use the CloneDirectory syntax: '?' matches one character and
/// '*' any run inside one segment, a standalone '**' spans any number of segments, and a pattern without
/// wildcards names a literal directory or file and covers its subtree. Matching is case-insensitive on Windows.</summary>
public sealed record WorkspaceGlobRequest
{
    public IReadOnlyList<string> Include { get; init; } = ["**"];
    public IReadOnlyList<string> Exclude { get; init; } = [];
    /// <summary>Include regular files. Enabled by default.</summary>
    public bool Files { get; init; } = true;
    /// <summary>Include directories. Directories also match while a descendant can still match a rule.</summary>
    public bool Directories { get; init; }
    /// <summary>Include file links, directory links and junctions as metadata. Link targets are never followed.</summary>
    public bool Links { get; init; }
    public int PageSize { get; init; } = 100;
}

/// <summary>Search request for Grep. Every member is bound to the cursors produced for it.</summary>
public sealed record WorkspaceGrepRequest
{
    /// <summary>Literal text, or a regular expression when Regex is set. Must not be empty.</summary>
    public required string Pattern { get; init; }
    /// <summary>Interpret Pattern as a .NET regular expression compiled for this page.</summary>
    public bool Regex { get; init; }
    public bool IgnoreCase { get; init; }
    /// <summary>Match against the whole decoded file so a match can span lines. In regex mode '.' also matches
    /// line breaks and '^'/'$' match line boundaries. Literal mode searches the decoded text verbatim.</summary>
    public bool Multiline { get; init; }
    public IReadOnlyList<string> Include { get; init; } = ["**"];
    public IReadOnlyList<string> Exclude { get; init; } = [];
    /// <summary>Context lines returned before the first line of each hit.</summary>
    public int Before { get; init; }
    /// <summary>Context lines returned after the last line of each hit.</summary>
    public int After { get; init; }
    /// <summary>Maximum hits per page. A reached limit sets Stats.HitLimitReached and returns a cursor.</summary>
    public int MaxMatches { get; init; } = 100;
    /// <summary>Larger files are skipped and counted in Stats.SkippedTooLarge.</summary>
    public int MaxFileBytes { get; init; } = 4 << 20;
    /// <summary>Maximum file bytes scanned per page. At least one file is always scanned so pages make progress.</summary>
    public long MaxBytesScanned { get; init; } = 64L << 20;
    /// <summary>Per-match regular expression timeout. A file whose match times out is abandoned and counted.</summary>
    public TimeSpan RegexTimeout { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>One decoded line. Numbers start at one and follow the same splitting as FindText. Truncated reports
/// that the line exceeded the page byte budget: Text then holds the clipped prefix and the rest was skipped.</summary>
public sealed record WorkspaceTextLine(int Number, string Text, bool Truncated = false);

/// <summary>Bytes at a zero-based absolute offset of one regular file. TotalLength is the manifest length and
/// AtEnd reports that no further bytes follow Data in that file.</summary>
public sealed record WorkspaceByteRange(string Path, WorkspaceQuerySnapshot Snapshot, long Offset, long TotalLength, byte[] Data,
    bool AtEnd);

/// <summary>One page of decoded lines starting at the requested one-based StartLine. A clipped first line keeps
/// the page inside its byte budget; the cursor always continues at a line boundary.</summary>
public sealed record WorkspaceLinePage(string Path, WorkspaceQuerySnapshot Snapshot, int StartLine,
    IReadOnlyList<WorkspaceTextLine> Lines, WorkspaceLineCursor? Next)
{
    /// <summary>True when another page continues after these lines.</summary>
    public bool HasMore => Next != null;
}

/// <summary>One page of the immediate children of a directory in ordinal path order. TotalEntries counts every child.</summary>
public sealed record WorkspaceDirectoryPage(string Path, WorkspaceQuerySnapshot Snapshot, IReadOnlyList<TreeEntry> Entries,
    int TotalEntries, WorkspaceDirectoryCursor? Next)
{
    /// <summary>True when another page continues after these entries.</summary>
    public bool HasMore => Next != null;
}

/// <summary>One page of glob matches in ordinal path order. TotalMatches counts every match in the snapshot.</summary>
public sealed record WorkspaceGlobPage(WorkspaceQuerySnapshot Snapshot, IReadOnlyList<TreeEntry> Entries, int TotalMatches,
    WorkspaceGlobCursor? Next)
{
    /// <summary>True when another page continues after these entries.</summary>
    public bool HasMore => Next != null;
}

/// <summary>One grep hit. Line and column numbers are one-based and columns count UTF-16 characters. EndLine and
/// EndColumn point one past the last matched character, so a multiline match ends on a later line. Text is the
/// matched text, LineText the whole first line of the hit, and Before/After the requested context lines.</summary>
public sealed record WorkspaceGrepHit(string Path, int Line, int Column, int EndLine, int EndColumn, string Text, string LineText,
    IReadOnlyList<WorkspaceTextLine> Before, IReadOnlyList<WorkspaceTextLine> After);

/// <summary>Work and skip counters for one grep page. FilesScanned counts every regular file that was read,
/// including files later skipped as binary or non-UTF-8. Timeouts counts files abandoned after a regular
/// expression timeout; hits found before that point are kept. Links matching the rules are counted as they are
/// passed in ordinal order. A damaged stored payload throws instead of skipping.</summary>
public sealed record WorkspaceGrepStats(int FilesScanned, int FilesMatched, long BytesScanned, int Hits, int SkippedLinks,
    int SkippedTooLarge, int SkippedBinary, int SkippedInvalidUtf8, int SkippedReadErrors, int Timeouts, bool BudgetExhausted,
    bool HitLimitReached)
{
    /// <summary>Number of files skipped for any reason, excluding regular expression timeouts.</summary>
    public int SkippedFiles => SkippedLinks + SkippedTooLarge + SkippedBinary + SkippedInvalidUtf8 + SkippedReadErrors;
}

/// <summary>One grep page. Hits are ordered by path and line; Next continues after the last scanned position.</summary>
public sealed record WorkspaceGrepPage(WorkspaceQuerySnapshot Snapshot, IReadOnlyList<WorkspaceGrepHit> Hits, WorkspaceGrepStats Stats,
    WorkspaceGrepCursor? Next)
{
    /// <summary>True when another page continues after the last scanned position.</summary>
    public bool HasMore => Next != null;
}
