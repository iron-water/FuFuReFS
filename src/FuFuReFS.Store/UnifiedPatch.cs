namespace FuFuReFS.Store;

/// <summary>The content operation one unified patch file section describes.</summary>
public enum UnifiedPatchAction
{
    /// <summary>The file is absent at the expected head and is created by the section.</summary>
    Create = 0,
    /// <summary>The file exists at the expected head and is rewritten by the section.</summary>
    Modify = 1,
    /// <summary>The file exists at the expected head and is removed by the section.</summary>
    Delete = 2
}

/// <summary>Role of one line inside a unified diff hunk.</summary>
public enum UnifiedPatchLineKind
{
    /// <summary>The line must match unchanged on both sides.</summary>
    Context = 0,
    /// <summary>The line is added to the new side.</summary>
    Add = 1,
    /// <summary>The line is removed from the old side.</summary>
    Remove = 2
}

/// <summary>Line terminator choice for lines that a patch adds to a file.</summary>
public enum UnifiedPatchNewLine
{
    /// <summary>Preserve existing files' dominant style; new files use the patch's line terminator.</summary>
    Auto = 0,
    /// <summary>Terminate added lines with LF (0x0A).</summary>
    Lf = 1,
    /// <summary>Terminate added lines with CRLF (0x0D 0x0A).</summary>
    CrLf = 2,
    /// <summary>Terminate added lines with CR (0x0D).</summary>
    Cr = 3
}

/// <summary>Bounds applied while parsing one unified patch. All limits are checked before work is kept.</summary>
public sealed record UnifiedPatchParseOptions
{
    /// <summary>Maximum UTF-8 bytes accepted for the whole patch text. Default 16 MiB.</summary>
    public int MaxBytes { get; init; } = 16 << 20;
    /// <summary>Maximum number of file sections. Default 4096.</summary>
    public int MaxFiles { get; init; } = 4096;
}

/// <summary>Bounds and newline behavior for previewing or applying a parsed unified patch.</summary>
public sealed record UnifiedPatchApplyOptions
{
    /// <summary>Terminator used for added lines. Auto (default) preserves the target file's dominant
    /// newline, while a new file uses the terminator recorded on each patch line.</summary>
    public UnifiedPatchNewLine NewLine { get; init; } = UnifiedPatchNewLine.Auto;
    /// <summary>Maximum bytes read for one existing target and written for one result. Default 8 MiB.</summary>
    public long MaxFileBytes { get; init; } = 8 << 20;
    /// <summary>Maximum lines one existing or resulting file may have. Must be positive. Default 50000.</summary>
    public int MaxLines { get; init; } = 50_000;
    /// <summary>Maximum summed bytes of all resulting file contents kept for one atomic apply. Default 64 MiB.</summary>
    public long MaxTotalBytes { get; init; } = 64 << 20;
    /// <summary>Create missing ancestor directories for added files in the same change set. Default true.</summary>
    public bool CreateMissingDirectories { get; init; } = true;
}

/// <summary>Bounds and selection for exporting one unified patch between two generations.</summary>
public sealed record UnifiedPatchExportOptions
{
    /// <summary>Unchanged context lines around each change. Zero exports minimal hunks. Default 3.</summary>
    public int ContextLines { get; init; } = 3;
    /// <summary>Maximum bytes read for one side of one file. Default 8 MiB.</summary>
    public long MaxBytes { get; init; } = 8 << 20;
    /// <summary>Maximum lines one version may contain. Must be positive. Default 50000.</summary>
    public int MaxLines { get; init; } = 50_000;
    /// <summary>Line-comparison work budget in cells per file. Default 32 million.</summary>
    public long MaxDiffCells { get; init; } = 32_000_000;
    /// <summary>Line terminator used between patch lines. Auto (default) follows each file's dominant
    /// newline and keeps the original terminator of exported source lines so new files round-trip.</summary>
    public UnifiedPatchNewLine NewLine { get; init; } = UnifiedPatchNewLine.Auto;
    /// <summary>Optional path selection. An explicit non-file, untracked or missing path is rejected;
    /// null exports every changed mutable tracked regular file.</summary>
    public IReadOnlyCollection<string>? Paths { get; init; }
}

/// <summary>One parsed hunk line. Text excludes the patch transport terminator; a leading BOM or any
/// other character of the target line is part of Text.</summary>
public sealed class UnifiedPatchLine
{
    public UnifiedPatchLineKind Kind { get; }
    public string Text { get; }
    /// <summary>True when the following <c>\ No newline at end of file</c> marker applies to this line.</summary>
    public bool NoNewline { get; }
    /// <summary>Terminator that followed this line in the patch text; for exported hunk lines this is the
    /// source file line's terminator. Empty when the source line had no terminator.</summary>
    internal string TransportNewLine { get; }

    internal UnifiedPatchLine(UnifiedPatchLineKind kind, string text, bool noNewline, string transportNewLine)
    {
        Kind = kind;
        Text = text;
        NoNewline = noNewline;
        TransportNewLine = transportNewLine;
    }

    internal UnifiedPatchLine WithNoNewline() => new(Kind, Text, true, TransportNewLine);
}

/// <summary>One unified diff hunk with validated coordinates and line counts. Starts are one based when
/// the matching count is positive; a zero count uses the number of preceding lines, as in standard diffs.</summary>
public sealed class UnifiedPatchHunk
{
    public int OldStart { get; }
    public int OldCount { get; }
    public int NewStart { get; }
    public int NewCount { get; }
    public IReadOnlyList<UnifiedPatchLine> Lines { get; }

    internal UnifiedPatchHunk(int oldStart, int oldCount, int newStart, int newCount, IReadOnlyList<UnifiedPatchLine> lines)
    {
        OldStart = oldStart;
        OldCount = oldCount;
        NewStart = newStart;
        NewCount = newCount;
        Lines = lines;
    }
}

/// <summary>One parsed file section. Path is already normalized to the store's relative path form;
/// Action is derived from which header names <c>/dev/null</c>.</summary>
public sealed class UnifiedPatchFile
{
    public string Path { get; }
    public UnifiedPatchAction Action { get; }
    public IReadOnlyList<UnifiedPatchHunk> Hunks { get; }
    /// <summary>Dominant terminator of the section's patch lines, used as a fallback for new files.</summary>
    internal string PreferredNewLine { get; }

    internal UnifiedPatchFile(string path, UnifiedPatchAction action, IReadOnlyList<UnifiedPatchHunk> hunks, string preferredNewLine)
    {
        Path = path;
        Action = action;
        Hunks = hunks;
        PreferredNewLine = preferredNewLine;
    }
}

/// <summary>An immutable parsed multi-file unified patch. Empty documents are valid and apply as a
/// strict-head no-op.</summary>
public sealed class UnifiedPatchDocument
{
    public IReadOnlyList<UnifiedPatchFile> Files { get; }
    public bool IsEmpty => Files.Count == 0;

    internal UnifiedPatchDocument(IReadOnlyList<UnifiedPatchFile> files) => Files = files;
}

/// <summary>Planned outcome for one patch file section. Lengths and digests are computed from the
/// exact expected head and validated result bytes, not from the patch text.</summary>
public sealed record UnifiedPatchFileChange
{
    public required string Path { get; init; }
    public required UnifiedPatchAction Action { get; init; }
    /// <summary>True when a regular file existed at the path in the expected head.</summary>
    public required bool Existed { get; init; }
    /// <summary>Bytes of the existing file, or zero when it is created.</summary>
    public long OldLength { get; init; }
    /// <summary>Bytes of the resulting file, or zero when it is deleted.</summary>
    public long NewLength { get; init; }
    public string? OldSha256 { get; init; }
    public string? NewSha256 { get; init; }
    public int Hunks { get; init; }
    public int LinesAdded { get; init; }
    public int LinesRemoved { get; init; }
    /// <summary>True when the section changes the stored bytes or presence. A modify section that
    /// reproduces identical bytes reports false and publishes no new generation.</summary>
    public bool ContentChanged { get; init; }
}

/// <summary>Exact validation result against one expected head. ObservedHead is the branch head seen
/// when the preview ran; CanApply is false when it no longer equals ExpectedHead.</summary>
public sealed record UnifiedPatchPreview
{
    public required GenerationId ExpectedHead { get; init; }
    public required GenerationId ObservedHead { get; init; }
    public IReadOnlyList<string> Directories { get; init; } = [];
    public IReadOnlyList<UnifiedPatchFileChange> Files { get; init; } = [];
    public bool HeadMatches => ExpectedHead == ObservedHead;
    public bool CanApply => HeadMatches;
    public bool IsEmpty => Files.Count == 0;
}

/// <summary>Outcome of an atomic patch apply. Published is false when the expected head moved before
/// publication (nothing was written); Changed is true only when this call advanced the branch.</summary>
public sealed record UnifiedPatchResult
{
    public required bool Published { get; init; }
    public required GenerationId Head { get; init; }
    public required bool Changed { get; init; }
    public IReadOnlyList<string> Directories { get; init; } = [];
    public IReadOnlyList<UnifiedPatchFileChange> Files { get; init; } = [];
}
