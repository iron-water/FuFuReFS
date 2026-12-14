namespace FuFuReFS.Store;

/// <summary>
/// Capabilities a workspace backend promises. Hosts branch on these flags instead of probing the file system
/// or switching on backend types.
/// </summary>
[Flags]
public enum WorkspaceCapability
{
    None = 0,
    /// <summary>Contents are shared with a snapshot through ReFS block cloning.</summary>
    BlockClone = 1 << 0,
    /// <summary>Contents are materialized by byte copies, so any file system and volume works.</summary>
    PhysicalCopy = 1 << 1,
    /// <summary>The backend keeps read-only generations and can restore them in place.</summary>
    Generations = 1 << 2,
    /// <summary>Publication fails instead of replacing a branch head that moved after the fork.</summary>
    PublishCompareAndSwap = 1 << 3,
    /// <summary>Symbolic links and junctions survive a fork and a restore.</summary>
    Links = 1 << 4,
    /// <summary>History lives in an external object database (for example Git); only identifiers cross the contract.</summary>
    ExternalHistory = 1 << 5,
    /// <summary>Checkpoints use an incremental change source instead of scanning the whole tree.</summary>
    Incremental = 1 << 6,
    /// <summary>
    /// Publication is limited to a reference namespace this backend owns. Callers asking for any other branch
    /// get a <see cref="NotSupportedException"/> instead of a silent write into foreign references.
    /// </summary>
    PublishOwnNamespace = 1 << 7,
    ConflictWatch = 1 << 8,
    HotRefresh = 1 << 9,
}

/// <summary>
/// Request for the fork action. Generation backends fork a branch head; other backends materialize a source
/// tree (a Git commit or a plain directory).
/// </summary>
public sealed record ForkRequest
{
    /// <summary>Directory the backend creates. It must not exist yet; the backend never reuses existing content.</summary>
    public required string Destination { get; init; }
    /// <summary>Branch whose head is forked. Generation backends require it.</summary>
    public string? Branch { get; init; }
    /// <summary>Optional exact generation. Backends that only fork the current head reject any other value.</summary>
    public GenerationId? Generation { get; init; }
    /// <summary>Source used by backends that materialize a tree instead of referencing a generation.</summary>
    public string? Source { get; init; }
    /// <summary>Full clone options for backends that materialize by cloning.</summary>
    public CloneOptions? CloneOptions { get; init; }
    /// <summary>Opt in to background completion for generation-backed forks.</summary>
    public DeferredForkOptions? Deferred { get; init; }
}

/// <summary>Result of the checkpoint action: the generation now materialized in the workspace.</summary>
public readonly record struct CheckpointResult(GenerationId Generation, int ChangedPaths = 0);

/// <summary>
/// Result of the restore action (extra, beyond the four actions). <c>Protective</c> is the checkpoint taken
/// from the state that was replaced, so even a wrong restore can be undone.
/// </summary>
public readonly record struct RestoreResult(GenerationId Generation, GenerationId? Protective = null);

/// <summary>
/// A writable fork owned by one backend. Disposing releases the lease only; it never deletes the tree,
/// so a crashed host cannot lose user content through disposal.
/// </summary>
public abstract class WorkspaceHandle : IAsyncDisposable
{
    protected WorkspaceHandle(string root, string? branch, GenerationId generation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = root;
        Branch = branch;
        Generation = generation;
    }

    /// <summary>Absolute workspace directory.</summary>
    public string Root { get; }

    /// <summary>Branch this workspace publishes to, or null when the backend has no branch pointer.</summary>
    public string? Branch { get; }

    /// <summary>Materialized generation. Checkpoint and restore move it; forks and diff inputs use it as "now".</summary>
    public GenerationId Generation { get; private set; }

    /// <summary>Release the lease. Idempotent; the destroy action is the only operation that deletes files.</summary>
    public abstract ValueTask DisposeAsync();

    public virtual Task EnsureMaterializedAsync(string relativePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = ReFS.CheckedRelative(relativePath);
        return Task.CompletedTask;
    }

    public virtual ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Root);
    }

    /// <summary>
    /// Record the generation that is now materialized. Backends call it after checkpoint, publish and restore;
    /// it is the only state the four actions share through this handle.
    /// </summary>
    protected void Advance(GenerationId generation) => Generation = generation;
}

/// <summary>
/// The four actions every workspace backend provides: fork, checkpoint, publish and destroy.
/// Checkpoint and publish are deliberately separate: a checkpoint never moves a branch head, and a publish
/// states the generation the caller expects to replace, so two workspaces cannot overwrite each other silently.
/// <see cref="RestoreAsync"/> stays available on top of the four actions.
/// Diff is a query over generations and stays a <see cref="Workspace"/> operation, not a backend action.
/// </summary>
public interface IWorkspaceBackend
{
    /// <summary>Stable backend name, for example "refs", "copy" or "git".</summary>
    string Name { get; }

    /// <summary>Declared capabilities; hosts decide policy from these flags.</summary>
    WorkspaceCapability Capabilities { get; }

    /// <summary>Create a writable workspace from a branch, a generation or a source tree.</summary>
    ValueTask<WorkspaceHandle> ForkAsync(ForkRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persist the workspace as a new generation on its own branch state. Never advances a branch head;
    /// the returned generation is what <see cref="PublishAsync"/> can publish afterwards.
    /// </summary>
    ValueTask<CheckpointResult> CheckpointAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Move the workspace's branch head from <paramref name="expected"/> to the handle's current generation.
    /// Returns <see cref="PublishResult.Published"/> false when the head is no longer <paramref name="expected"/>,
    /// so the caller can re-fork or merge instead of losing work. Backends that cannot safely own a branch
    /// pointer throw <see cref="NotSupportedException"/> and never advertise <see cref="WorkspaceCapability.PublishCompareAndSwap"/>.
    /// </summary>
    ValueTask<PublishResult> PublishAsync(WorkspaceHandle workspace, GenerationId expected, CancellationToken cancellationToken = default);

    /// <summary>Materialize an earlier generation in place, first checkpointing the current state.</summary>
    ValueTask<RestoreResult> RestoreAsync(WorkspaceHandle workspace, GenerationId generation, CancellationToken cancellationToken = default);

    /// <summary>Delete the trees this workspace owns and release its lease. Never touches content it does not own.</summary>
    ValueTask DestroyAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default);
}

/// <summary>Full clone report together with the backend that produced it.</summary>
public readonly record struct WorkspaceCloneReport(string Backend, string Root, CloneReport Report)
{
    /// <summary>True when a reference limit forced a physical copy; hosts usually rotate the base now.</summary>
    public bool Saturated => Report.ReferenceLimitFallbacks != 0;

    public bool UsedBlockCloning => Report.UsedBlockCloning;
}

/// <summary>
/// Lightweight, stateless clone entry point for callers that already own the tree and its lifetime
/// (staging, warm pools, base rotation). It takes the complete <see cref="CloneOptions"/> and returns the
/// complete <see cref="CloneReport"/>, including reference limit fallbacks and optional timings.
/// </summary>
public interface IWorkspaceCloner
{
    /// <summary>Stable name, for example "refs" or "copy".</summary>
    string Name { get; }

    /// <summary>Declared capabilities; "refs" may still fall back to a physical copy at run time.</summary>
    WorkspaceCapability Capabilities { get; }

    /// <summary>Clone a directory into a destination that must not exist yet.</summary>
    ValueTask<WorkspaceCloneReport> CloneAsync(string source, string destination, CloneOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Standalone cloner with no store, no lease and no branch state. Two instances cover the host's existing
/// non-versioned clones: <see cref="Auto"/> honours <see cref="CloneOptions.Mode"/>, <see cref="Physical"/>
/// copies bytes on every volume.
/// </summary>
public sealed class WorkspaceCloner : IWorkspaceCloner
{
    private readonly CloneMode mode;

    private WorkspaceCloner(string name, CloneMode mode)
    {
        Name = name;
        this.mode = mode;
    }

    /// <summary>Honours <see cref="CloneOptions.Mode"/>: block clone on ReFS, physical copy elsewhere.</summary>
    public static WorkspaceCloner Auto { get; } = new("refs", CloneMode.Auto);

    /// <summary>Always copies bytes, even when the options ask for block cloning.</summary>
    public static WorkspaceCloner Physical { get; } = new("copy", CloneMode.PhysicalCopy);

    public string Name { get; }

    public WorkspaceCapability Capabilities => mode == CloneMode.PhysicalCopy
        ? WorkspaceCapability.PhysicalCopy | WorkspaceCapability.Links
        : WorkspaceCapability.BlockClone | WorkspaceCapability.PhysicalCopy | WorkspaceCapability.Links;

    public ValueTask<WorkspaceCloneReport> CloneAsync(string source, string destination, CloneOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Clone(Name, mode, source, destination, options, cancellationToken));

    internal static WorkspaceCloneReport Clone(string name, CloneMode mode, string source, string destination,
        CloneOptions? options, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        options ??= new CloneOptions();
        if (mode == CloneMode.PhysicalCopy && options.Mode == CloneMode.RequireBlockClone)
            throw new NotSupportedException("The " + name + " backend copies bytes and cannot honour RequireBlockClone.");
        var effective = mode == CloneMode.PhysicalCopy ? options with { Mode = CloneMode.PhysicalCopy } : options;
        var report = ReFS.CloneDirectory(source, destination, effective, cancellationToken);
        return new(name, Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)), report);
    }
}

/// <summary>
/// Publication lost a race: the branch head is no longer the generation the workspace forked or last published.
/// The workspace keeps the checkpoint it just wrote, so the host can restore or re-publish after reconciling.
/// </summary>
public sealed class WorkspacePublishConflictException(GenerationId expected, GenerationId actual)
    : IOException("The branch head moved from " + expected + " to " + actual + ".")
{
    public GenerationId Expected { get; } = expected;

    public GenerationId Actual { get; } = actual;
}

/// <summary>
/// Shared implementation of the four actions on top of <see cref="SnapshotStore"/>.
/// The store owns generations, checkpoints and publication; a subclass only states how bytes are materialized.
/// </summary>
public abstract class SnapshotWorkspaceBackend : IWorkspaceBackend, IWorkspaceCloner
{
    private readonly CloneMode cloneMode;

    protected SnapshotWorkspaceBackend(SnapshotStore store, string name, WorkspaceCapability capabilities, CloneMode cloneMode)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (cloneMode is not (CloneMode.Auto or CloneMode.PhysicalCopy))
            throw new ArgumentOutOfRangeException(nameof(cloneMode), "A snapshot backend materializes with Auto or PhysicalCopy only.");
        Store = store;
        Name = name;
        Capabilities = capabilities | WorkspaceCapability.ConflictWatch | WorkspaceCapability.HotRefresh;
        var volume = ReFS.Probe(store.Root);
        if (!volume.SupportsBlockCloning) Capabilities &= ~WorkspaceCapability.BlockClone;
        if (volume.FileSystem != "ReFS") Capabilities &= ~WorkspaceCapability.Incremental;
        this.cloneMode = cloneMode;
    }

    /// <summary>Store that owns the branch pointers and read-only generations.</summary>
    public SnapshotStore Store { get; }

    public string Name { get; }

    public WorkspaceCapability Capabilities { get; }

    public ValueTask<WorkspaceHandle> ForkAsync(ForkRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Branch is not { Length: > 0 } branch)
            throw new ArgumentException("A snapshot backend forks a branch; set ForkRequest.Branch or use the git backend.", nameof(request));
        // An existing tree seeds a new branch once; it is captured, never modified.
        if (request.Source is { Length: > 0 } source && !Store.TryHead(branch, out _))
            Store.Initialize(branch, source, cancellationToken);
        var workspace = (request.Generation, request.Deferred) switch
        {
            ({ } id, { } options) => Store.ForkDeferred(id, request.Destination, options, cancellationToken),
            (null, { } options) => Store.ForkDeferred(branch, request.Destination, options, cancellationToken),
            ({ } id, null) => Store.Fork(id, request.Destination, cancellationToken),
            _ => Store.Fork(branch, request.Destination, cancellationToken)
        };
        return ValueTask.FromResult<WorkspaceHandle>(new StoreWorkspace(this, workspace, branch));
    }

    public ValueTask<CheckpointResult> CheckpointAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default)
    {
        var owned = Own(workspace);
        var checkpoint = owned.Workspace.Checkpoint(cancellationToken);
        owned.SetGeneration(checkpoint.Id);
        return ValueTask.FromResult(new CheckpointResult(checkpoint.Id, checkpoint.ChangedPaths));
    }

    public ValueTask<PublishResult> PublishAsync(WorkspaceHandle workspace, GenerationId expected, CancellationToken cancellationToken = default)
    {
        var owned = Own(workspace);
        return ValueTask.FromResult(Store.Publish(owned.Workspace, owned.Branch!, expected, null, cancellationToken));
    }

    public ValueTask<RestoreResult> RestoreAsync(WorkspaceHandle workspace, GenerationId generation,
        CancellationToken cancellationToken = default)
    {
        var owned = Own(workspace);
        // A local restore never moves the shared head.
        var protective = owned.Workspace.Restore(generation, cancellationToken);
        owned.SetGeneration(generation);
        return ValueTask.FromResult(new RestoreResult(generation, protective.Id));
    }

    public async ValueTask DestroyAsync(WorkspaceHandle workspace, CancellationToken cancellationToken = default)
    {
        var owned = Own(workspace, allowDestroyed: true);
        if (owned.Destroyed) return;
        owned.Workspace.Destroy(cancellationToken);
        owned.MarkDestroyed();
        await owned.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask<WorkspaceCloneReport> CloneAsync(string source, string destination, CloneOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(WorkspaceCloner.Clone(Name, cloneMode, source, destination,
            options ?? Store.Options.CloneOptions, cancellationToken));

    private StoreWorkspace Own(WorkspaceHandle workspace, bool allowDestroyed = false)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (workspace is not StoreWorkspace owned || !ReferenceEquals(owned.Backend, this))
            throw new ArgumentException("The workspace handle was not created by the " + Name + " backend.", nameof(workspace));
        if (!allowDestroyed) owned.ThrowIfUnusable();
        return owned;
    }

    /// <summary>Handle over a store workspace: the store keeps the lease, this type only tracks the generation.</summary>
    private sealed class StoreWorkspace(SnapshotWorkspaceBackend backend, Workspace workspace, string branch)
        : WorkspaceHandle(workspace.Root, branch, workspace.Current)
    {
        private bool disposed;

        internal SnapshotWorkspaceBackend Backend { get; } = backend;

        internal Workspace Workspace { get; } = workspace;

        public override Task EnsureMaterializedAsync(string relativePath, CancellationToken ct = default) =>
            Workspace.EnsureMaterializedAsync(relativePath, ct);

        public override ValueTask<string> GetExecutionRootAsync(CancellationToken ct = default) => Workspace.GetExecutionRootAsync(ct);

        internal bool Destroyed { get; private set; }

        internal void MarkDestroyed() => Destroyed = true;

        internal void SetGeneration(GenerationId generation) => base.Advance(generation);

        internal void ThrowIfUnusable()
        {
            if (Destroyed || disposed)
                throw new ObjectDisposedException(nameof(Workspace), "The workspace was destroyed or its lease was released.");
        }

        public override ValueTask DisposeAsync()
        {
            if (disposed) return default;
            disposed = true;
            return Workspace.DisposeAsync();
        }
    }
}

/// <summary>
/// Block cloning backend for ReFS volumes. Generations share content with their parent, so a fork costs
/// almost no bytes and checkpoints stay cheap. Refs block cloning may still fall back to a physical copy
/// under reference pressure; the clone report exposes that as <see cref="WorkspaceCloneReport.Saturated"/>.
/// </summary>
public sealed class RefsWorkspaceBackend : SnapshotWorkspaceBackend
{
    public const string BackendName = "refs";

    private const WorkspaceCapability Features =
        WorkspaceCapability.Generations | WorkspaceCapability.PublishCompareAndSwap | WorkspaceCapability.Incremental |
        WorkspaceCapability.Links | WorkspaceCapability.BlockClone | WorkspaceCapability.PhysicalCopy;

    public RefsWorkspaceBackend(SnapshotStore store) : base(store, BackendName, Features, CloneMode.Auto)
    {
        if (store.Options.CloneOptions.Mode == CloneMode.PhysicalCopy)
            throw new ArgumentException("The store is configured for physical copies; open it with RefsWorkspaceBackend or use the copy backend.", nameof(store));
    }

    public static RefsWorkspaceBackend Open(string root, StoreOptions? options = null) => new(SnapshotStore.Open(root, options));
}

/// <summary>
/// Physical copy backend for volumes without block cloning: forks and checkpoints are byte copies, so the
/// cost grows with tree size while the contract, branch pointers and restore semantics stay identical.
/// </summary>
public sealed class PhysicalCopyWorkspaceBackend : SnapshotWorkspaceBackend
{
    public const string BackendName = "copy";

    private const WorkspaceCapability Features =
        WorkspaceCapability.Generations | WorkspaceCapability.PublishCompareAndSwap |
        WorkspaceCapability.Links | WorkspaceCapability.PhysicalCopy;

    public PhysicalCopyWorkspaceBackend(SnapshotStore store) : base(store, BackendName, Features, CloneMode.PhysicalCopy)
    {
        if (store.Options.CloneOptions.Mode != CloneMode.PhysicalCopy)
            throw new ArgumentException("Open the store with StoreOptions.CloneOptions.Mode = PhysicalCopy, or use PhysicalCopyWorkspaceBackend.Open.", nameof(store));
    }

    /// <summary>Open a store whose forks, checkpoints and clones always copy bytes.</summary>
    public static PhysicalCopyWorkspaceBackend Open(string root, StoreOptions? options = null)
    {
        options ??= new StoreOptions();
        if (options.CloneOptions.Mode == CloneMode.RequireBlockClone)
            throw new ArgumentException("A physical copy backend cannot open a store that requires block cloning.", nameof(options));
        return new(SnapshotStore.Open(root, options with { CloneOptions = options.CloneOptions with { Mode = CloneMode.PhysicalCopy } }));
    }
}
