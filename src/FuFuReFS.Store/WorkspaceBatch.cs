using System.Globalization;
using System.Text;

namespace FuFuReFS.Store;

/// <summary>Stage one batch item has reached. <see cref="Failed"/> is sticky; cancellation never lowers a stage.</summary>
public enum WorkspaceBatchState { Pending, Branched, Planned, Forked, Checkpointed, Failed }

/// <summary>Validated settings for <see cref="SnapshotStore.BeginWorkspaceBatch"/>.</summary>
/// <remarks>
/// A batch owns one unique child directory below <see cref="Directory"/> and one logical branch per item. Both are
/// private to the batch: every work directory is created below that child and every branch is created by the batch
/// itself, so releasing a batch can only ever touch what it created. See <see cref="WorkspaceBatch"/> for the phases.
/// </remarks>
public sealed record WorkspaceBatchOptions
{
    /// <summary>Branch whose head is read once and fixed as the one source generation of the whole batch. The batch
    /// creates an anchor branch at that generation, so the store keeps it and its data alive until the batch is disposed.</summary>
    public string SourceBranch { get; init; } = "main";

    /// <summary>Prefix of the logical branch names created by this batch: <c>&lt;prefix&gt;-&lt;index&gt;</c>.</summary>
    public string BranchPrefix { get; init; } = "batch";

    /// <summary>Absolute existing real directory outside the store. The batch creates one unique child below it.</summary>
    public string Directory { get; init; } = "";

    /// <summary>Number of independent items. Each item owns one branch and one work directory.</summary>
    public int Count { get; init; } = 1;

    /// <summary>Upper bound of items running at the same time. Zero lets the batch pick and adapt its own width.</summary>
    public int MaxParallelism { get; init; }

    /// <summary>Adjust round width to measured CPU load. Disable to dispatch the configured maximum
    /// in every full round. The scheduler and the OS still determine actual simultaneous execution.</summary>
    public bool AdaptiveParallelism { get; init; } = true;

    /// <summary>Retire the batch branches together with the leases. A branch that no longer points at the batch head is kept.</summary>
    public bool DeleteBranches { get; init; } = true;

    /// <summary>Audit metadata attached to every plan commit and checkpoint of this batch.</summary>
    public CommitMetadata? Metadata { get; init; }

    /// <summary>Largest accepted <see cref="Count"/>.</summary>
    public const int MaxItems = 1024;

    /// <summary>Largest accepted <see cref="MaxParallelism"/>.</summary>
    public const int MaxParallelismLimit = 64;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(SourceBranch);
        ArgumentException.ThrowIfNullOrWhiteSpace(BranchPrefix);
        if (BranchPrefix.Length > 48)
            throw new ArgumentOutOfRangeException(nameof(BranchPrefix), "BranchPrefix must not exceed 48 characters.");
        foreach (char c in BranchPrefix)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                throw new ArgumentException("BranchPrefix may contain only letters, digits, '-', '_' and '.'.", nameof(BranchPrefix));
        if (Count < 1 || Count > MaxItems)
            throw new ArgumentOutOfRangeException(nameof(Count), $"Count must be between one and {MaxItems}.");
        if (MaxParallelism < 0 || MaxParallelism > MaxParallelismLimit)
            throw new ArgumentOutOfRangeException(nameof(MaxParallelism), $"MaxParallelism must be zero or between one and {MaxParallelismLimit}.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Directory);
        if (!Path.IsPathFullyQualified(Directory))
            throw new ArgumentException("The batch directory must be an absolute path.", nameof(Directory));
    }
}

/// <summary>
/// Edits shared by every item of one batch. The plan is validated once against the fixed source generation when the
/// batch starts, then replayed into one <see cref="ChangeSet"/> per branch: N items pay for one plan, not N plans.
/// </summary>
/// <remarks>
/// The plan is an ordered list. A write or a delete may target a name that an earlier step of the same plan created,
/// and every other path must already exist in the fixed source generation. Validation never touches a branch, so a
/// rejected plan leaves no directory, no branch and no generation behind.
/// </remarks>
public sealed class WorkspaceBatchPlan
{
    private enum StepKind { Write, CreateDirectory, Delete, EditText }
    private readonly record struct Step(StepKind Kind, string Path, byte[]? Bytes, string? OldText, string? NewText, bool Recursive,
        int MaxBytes = 0);
    private readonly List<Step> steps = [];
    private bool sealedOff;

    /// <summary>Number of operations in the plan.</summary>
    public int Count => steps.Count;

    /// <summary>Create or overwrite a regular file. The parent directory must exist in the fixed source generation or be created earlier in this plan.</summary>
    public WorkspaceBatchPlan Write(string path, ReadOnlySpan<byte> content)
    {
        Open();
        steps.Add(new(StepKind.Write, Relative(path), content.ToArray(), null, null, false));
        return this;
    }

    /// <summary>Write UTF-8 text to a regular file.</summary>
    public WorkspaceBatchPlan WriteText(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Write(path, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Create one directory that does not exist in the fixed source generation.</summary>
    public WorkspaceBatchPlan CreateDirectory(string path)
    {
        Open();
        steps.Add(new(StepKind.CreateDirectory, Relative(path), null, null, null, false));
        return this;
    }

    /// <summary>Delete a tracked file or directory that exists in the fixed source generation or was created by this plan.</summary>
    public WorkspaceBatchPlan Delete(string path, bool recursive = false)
    {
        Open();
        steps.Add(new(StepKind.Delete, Relative(path), null, null, null, recursive));
        return this;
    }

    /// <summary>Replace one unambiguous UTF-8 match in a file that exists in the fixed source generation.
    /// <paramref name="maxBytes"/> is the largest file size the edit accepts, exactly as in <see cref="ChangeSet.EditText"/>;
    /// it is validated against the source file and replayed unchanged into every branch.</summary>
    public WorkspaceBatchPlan EditText(string path, string oldText, string newText, int maxBytes = 4 << 20)
    {
        Open();
        ArgumentException.ThrowIfNullOrEmpty(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (oldText.Contains('\0') || newText.Contains('\0')) throw new ArgumentException("NUL in text edit.", nameof(newText));
        steps.Add(new(StepKind.EditText, Relative(path), null, oldText, newText, false, maxBytes));
        return this;
    }

    private static string Relative(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ReFS.CheckedRelative(path);
    }

    private void Open()
    {
        if (sealedOff) throw new InvalidOperationException("This plan is already attached to a batch and is immutable.");
    }

    /// <summary>Validates the whole plan once against the fixed source generation and freezes it.</summary>
    internal void Validate(TreeManifest manifest)
    {
        if (sealedOff) throw new InvalidOperationException("This plan is already attached to a batch and is immutable.");
        var created = new HashSet<string>(ReFS.PathComparer);
        // Length each path holds after the steps before it: a written file, an edited file, or -1 once deleted.
        var lengths = new Dictionary<string, long>(ReFS.PathComparer);
        foreach (var step in steps)
        {
            var existing = manifest.GetEntry(step.Path);
            switch (step.Kind)
            {
                case StepKind.CreateDirectory:
                    if (existing != null || !created.Add(step.Path))
                        throw new ArgumentException($"The plan creates the directory '{step.Path}' twice or over an existing entry.", nameof(manifest));
                    break;
                case StepKind.Write:
                    if (existing is { Kind: EntryKind.Directory })
                        throw new ArgumentException($"The plan writes over the directory '{step.Path}'.", nameof(manifest));
                    RequireParent(manifest, created, step.Path);
                    lengths[step.Path] = step.Bytes?.Length ?? 0;
                    break;
                case StepKind.Delete:
                    if (existing == null && !created.Contains(step.Path) && !lengths.ContainsKey(step.Path))
                        throw new ArgumentException($"The plan deletes '{step.Path}', which the source generation does not contain.", nameof(manifest));
                    lengths[step.Path] = -1;
                    break;
                case StepKind.EditText:
                    if (existing is not { Kind: EntryKind.File })
                        throw new ArgumentException($"The plan edits '{step.Path}', which is not a tracked file of the source generation.", nameof(manifest));
                    long length = lengths.TryGetValue(step.Path, out var planned) ? planned : existing.Length;
                    if (length < 0)
                        throw new ArgumentException($"The plan edits '{step.Path}' after deleting it.", nameof(manifest));
                    // The same bound ChangeSet.EditText enforces, checked here before a branch is touched.
                    if (length > step.MaxBytes)
                        throw new ArgumentException($"The plan edits '{step.Path}' with maxBytes {step.MaxBytes}, but the file holds {length} bytes.", nameof(manifest));
                    lengths[step.Path] = length;
                    break;
            }
        }
        sealedOff = true;
    }

    private static void RequireParent(TreeManifest manifest, HashSet<string> created, string path)
    {
        string? parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return;
        if (manifest.GetEntry(parent) is { Kind: EntryKind.Directory } || created.Contains(parent)) return;
        throw new ArgumentException($"The plan writes '{path}', whose parent directory does not exist in the source generation.", nameof(path));
    }

    /// <summary>Replays the validated steps into one branch batch. The caller commits and disposes the set.</summary>
    internal void Apply(ChangeSet changes)
    {
        if (!sealedOff) throw new InvalidOperationException("A plan must be validated by a batch before it is applied.");
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case StepKind.Write: changes.Write(step.Path, step.Bytes); break;
                case StepKind.CreateDirectory: changes.CreateDirectory(step.Path); break;
                case StepKind.Delete: changes.Delete(step.Path, step.Recursive); break;
                case StepKind.EditText: changes.EditText(step.Path, step.OldText!, step.NewText!, step.MaxBytes); break;
            }
        }
    }
}

/// <summary>One item of a batch: one logical branch, one work directory and at most one live workspace lease.</summary>
public sealed class WorkspaceBatchItem
{
    private Workspace? workspace;

    internal WorkspaceBatchItem(int index, string branch, string path) => (Index, Branch, Path) = (index, branch, path);

    public int Index { get; }

    /// <summary>Logical branch created by the batch for this item.</summary>
    public string Branch { get; }

    /// <summary>Absolute work directory below the batch directory. It only ever exists while the item is materialized.</summary>
    public string Path { get; }

    /// <summary>Last stage this item completed. It stays unchanged when a phase is skipped by cancellation.</summary>
    public WorkspaceBatchState State { get; internal set; }

    /// <summary>Head this item currently owns: the pinned source before branching, the checkpoint id after one.</summary>
    public GenerationId Head { get; internal set; }

    /// <summary>Generation the item branch points at: the last generation this batch published on it.</summary>
    public GenerationId BranchHead { get; internal set; }

    /// <summary>The live lease, or null when the item is not materialized. Releasing never keeps it.</summary>
    public Workspace? Workspace => workspace;

    /// <summary>Last checkpoint this item produced, or null when it has not been checkpointed.</summary>
    public Checkpoint? Checkpoint { get; internal set; }

    /// <summary>First failure of this item. A failed item keeps its message for the whole batch.</summary>
    public string? Error { get; internal set; }

    /// <summary>True once the lease and the branch of this item were released.</summary>
    public bool Released { get; internal set; }

    /// <summary>Time spent on this item across the phases that touched it.</summary>
    public TimeSpan Elapsed { get; internal set; }

    internal void Hold(Workspace value) => workspace = value;

    internal Workspace? TakeWorkspace()
    {
        var held = workspace;
        workspace = null;
        return held;
    }

    internal void Fail(Exception failure)
    {
        Error ??= failure.GetType().Name + ": " + failure.Message;
        State = WorkspaceBatchState.Failed;
    }

    internal void Fail(string message)
    {
        Error ??= message;
        State = WorkspaceBatchState.Failed;
    }
}

/// <summary>Outcome of one item in one phase. <see cref="Failed"/> and <see cref="Skipped"/> describe that phase only.</summary>
public sealed record WorkspaceBatchItemResult(int Index, string Branch, WorkspaceBatchState State, GenerationId Head,
    int ChangedPaths, bool Incremental, bool Released, bool Failed, bool Skipped, string? Error, TimeSpan Elapsed);

/// <summary>Result and timings of one batch phase. Widths holds the number of items each round ran at once.</summary>
public sealed record WorkspaceBatchReport(string Phase, TimeSpan Elapsed, bool Cancelled, int Skipped,
    IReadOnlyList<int> Widths, IReadOnlyList<WorkspaceBatchItemResult> Items)
{
    /// <summary>Items this phase selected.</summary>
    public int Total => Items.Count;

    /// <summary>Items this phase failed.</summary>
    public int Failed => Items.Count(item => item.Failed);

    /// <summary>Items this phase completed, that is neither failed nor skipped.</summary>
    public int Completed => Total - Failed - Skipped;

    /// <summary>Largest number of items one round of this phase ran at once.</summary>
    public int PeakWidth => Widths.Count == 0 ? 0 : Widths.Max();

    /// <summary>Changed paths reported by the items this phase produced or carried.</summary>
    public long ChangedPaths => Items.Sum(item => (long)item.ChangedPaths);

    /// <summary>True when the phase finished every selected item without a failure or a skip.</summary>
    public bool AllCompleted => !Cancelled && Failed == 0 && Skipped == 0;

    /// <summary>First error of this phase, or null.</summary>
    public string? FirstError => Items.FirstOrDefault(item => item.Error != null)?.Error;
}

public sealed partial class SnapshotStore
{
    /// <summary>
    /// Starts a batch of independent logical branches over one fixed source generation.
    /// </summary>
    /// <param name="options">Validated batch settings. The batch creates one unique child directory below its directory.</param>
    /// <param name="plan">Edits shared by every item. Validated once against the pinned generation; immutable afterwards.</param>
    /// <param name="ct">Checked before the source generation is read and before anything is created.</param>
    /// <remarks>
    /// The batch reads <c>Head(options.SourceBranch)</c> once and that generation's manifest once, so a branch published
    /// later never changes what the batch works from. A generation identifier on its own is not a collection root, so
    /// the batch also creates one temporary anchor branch at that generation: the store keeps the generation and its
    /// data alive while the batch exists, and the anchor is retired when the batch is disposed.
    /// Nothing is created until every option, the plan, the batch directory and every branch name is accepted. The batch
    /// only writes below its own child directory and only creates branches that do not exist yet; releasing a branch
    /// happens only while it still points at the generation the batch published on it.
    /// </remarks>
    public WorkspaceBatch BeginWorkspaceBatch(WorkspaceBatchOptions options, WorkspaceBatchPlan? plan = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ct.ThrowIfCancellationRequested();
        var source = Head(options.SourceBranch);
        // One shared read of the fixed source generation: it validates the source and the plan for every item.
        var manifest = Manifest(source);
        plan?.Validate(manifest);
        string root = CheckBatchRoot(options.Directory);
        string name = "batch-" + Guid.NewGuid().ToString("N")[..12];
        string directory = Path.Combine(root, name);
        var items = new WorkspaceBatchItem[options.Count];
        for (int i = 0; i < items.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            string branch = options.BranchPrefix + "-" + i.ToString(CultureInfo.InvariantCulture);
            if (TryHead(branch, out _)) throw new InvalidOperationException("The batch branch already exists: " + branch);
            items[i] = new WorkspaceBatchItem(i, branch, Path.Combine(directory, "w-" + i.ToString("D4", CultureInfo.InvariantCulture)));
        }
        string anchor = name + "-source";
        if (TryHead(anchor, out _)) throw new InvalidOperationException("The batch anchor branch already exists: " + anchor);
        Native.NewDirectory(directory);
        try
        {
            ct.ThrowIfCancellationRequested();
            // A branch head is a collection root, a bare generation id is not: the anchor keeps the pinned generation
            // and its data available for the whole life of the batch, even when the source branch moves on.
            using var logical = CreateLogicalWorkspace(anchor, source, ct);
        }
        catch
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
        return new WorkspaceBatch(this, options, plan, source, name, directory, anchor, items);
    }

    // The batch only works below one unique child of this directory. It must be a real, existing, absolute directory
    // outside the store, so nothing a batch creates or releases can reach store data or a caller's own tree.
    private string CheckBatchRoot(string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("The batch directory must be an absolute path.", nameof(directory));
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        string storeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        if (ReFS.PathComparer.Equals(root, storeRoot) || IsUnderBatchPath(root, storeRoot) || IsUnderBatchPath(storeRoot, root))
            throw new ArgumentException("The batch directory must not overlap the store directory.", nameof(directory));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        ReFS.NoLinks(root);
        return root;
    }

    private static bool IsUnderBatchPath(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != "." && !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }
}
