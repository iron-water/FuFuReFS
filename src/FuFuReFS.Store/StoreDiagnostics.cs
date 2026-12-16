using System.Text.Json;

namespace FuFuReFS.Store;

/// <summary>Identifies the kind of reference that protects a generation from collection.</summary>
public enum GenerationRootKind
{
    /// <summary>A branch head.</summary>
    Head,
    /// <summary>An explicit pin.</summary>
    Pin,
    /// <summary>The base generation recorded by a workspace binding.</summary>
    WorkspaceBase,
    /// <summary>The current generation recorded by a workspace binding.</summary>
    WorkspaceCurrent
}

/// <summary>A named reference to a generation. Head uses the branch name, Pin the generation id and
/// workspace kinds the recorded workspace root.</summary>
public sealed record GenerationRoot(GenerationRootKind Kind, string Name)
{
    public override string ToString() => Kind + ":" + Name;
}

/// <summary>A read-only finding. Diagnostics never repair, delete or rewrite store state.</summary>
/// <remarks>Common codes: branch-pointer, pin, workspace, root, generation, reclaimed-root, chain, cycle,
/// manifest, generations-entry, payload-missing, payload-length, payload-hash, payload-writable,
/// payload-metadata, reclaims and reclaim-identity.</remarks>
public sealed record StoreDiagnosticIssue(string Code, string Subject, string Detail);

/// <summary>Per-workspace lease marker state observed without creating, holding or deleting a lease.</summary>
public enum WorkspaceLeaseState
{
    /// <summary>No lease marker file exists for the binding.</summary>
    Missing,
    /// <summary>The marker exists and could be opened exclusively, so no live handle holds it.</summary>
    Idle,
    /// <summary>The marker exists but could not be opened exclusively; a live lease normally holds it.</summary>
    Active
}

/// <summary>Read-only branch head status. The referenced generation may be unavailable after collection.</summary>
public sealed record BranchStatus(string Name, GenerationId Head, RevisionInfo? Revision, bool Pinned, string? Error)
{
    /// <summary>True when the head manifest was read and its payloads were not reclaimed.</summary>
    public bool HeadAvailable => Revision is { DataReclaimed: false };
}

/// <summary>Read-only view of one workspace binding and its recorded root. No lease is taken and the root is
/// never traversed. Error only reports binding or root observation problems; unreadable generations leave
/// BaseRevision or CurrentRevision null.</summary>
public sealed record WorkspaceStatus(
    string? Root,
    bool Owned,
    GenerationId Base,
    GenerationId Current,
    bool Incomplete,
    bool RootPresent,
    bool RootIsLink,
    bool? IdentityMatches,
    WorkspaceLeaseState Lease,
    RevisionInfo? BaseRevision,
    RevisionInfo? CurrentRevision,
    string? Error)
{
    public bool BaseAvailable => BaseRevision is { DataReclaimed: false };
    public bool CurrentAvailable => CurrentRevision is { DataReclaimed: false };
}

/// <summary>Retention metadata for one generation manifest. Nothing is collected or marked.</summary>
public sealed record GenerationRetention(
    GenerationId Id,
    RevisionInfo? Revision,
    bool Pinned,
    bool Reachable,
    bool DataReclaimed,
    IReadOnlyList<GenerationRoot> Roots,
    string? Error);

/// <summary>Read-only retention view built from branch heads, pins, workspace bindings and manifests.
/// Collection stays with CollectGarbage, whose DryRun reports what would be swept without deleting.</summary>
public sealed record RetentionReport(
    IReadOnlyList<BranchStatus> Branches,
    IReadOnlyList<GenerationId> Pins,
    IReadOnlyList<WorkspaceStatus> Workspaces,
    IReadOnlyList<GenerationRetention> Generations,
    IReadOnlyList<StoreDiagnosticIssue> Issues)
{
    /// <summary>Generations whose payloads carry a data.reclaimed marker.</summary>
    public int Expired => Generations.Count(g => g.DataReclaimed);
    /// <summary>Generations whose logical history was explicitly truncated.</summary>
    public int Truncated => Generations.Count(g => g.Revision is { HistoryTruncated: true });
    /// <summary>Manifests that no branch head, pin or workspace reaches through logical or storage parents.</summary>
    public int Unreachable => Generations.Count(g => !g.Reachable);
}

/// <summary>A durable deferred-destruction record under reclaims. LogicalBytes is the sum of file lengths
/// enumerated at admission, excluding links; it is not physical allocation.</summary>
public sealed record ReclaimStatus(
    string Name,
    string Root,
    Guid Identity,
    long LogicalBytes,
    string? Failure,
    bool MovePending,
    bool TargetPresent,
    bool? TargetIdentityMatches);

/// <summary>Read-only recovery view of queued destruction, unfinished forks and interrupted staging.
/// It never moves, deletes, drains or repairs anything.</summary>
public sealed record RecoveryReport(
    IReadOnlyList<ReclaimStatus> Reclaims,
    IReadOnlyList<WorkspaceStatus> IncompleteWorkspaces,
    IReadOnlyList<WorkspaceStatus> StaleWorkspaces,
    IReadOnlyList<GenerationId> StagingGenerations,
    IReadOnlyList<GenerationRoot> UnavailableRoots,
    IReadOnlyList<StoreDiagnosticIssue> Issues)
{
    public bool NeedsAttention => Reclaims.Count != 0 || IncompleteWorkspaces.Count != 0 || StaleWorkspaces.Count != 0 ||
        StagingGenerations.Count != 0 || UnavailableRoots.Count != 0 || Issues.Count != 0;
}

public sealed partial class SnapshotStore
{
    private static bool IsDiagnosticError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException or
        JsonException or NotSupportedException or ArgumentException or OverflowException;

    /// <summary>Lists branch heads in ordinal name order. Reads without taking a lease or following links.</summary>
    public IReadOnlyList<BranchStatus> ListBranches(CancellationToken ct = default)
    {
        using var access = Enter(ct);
        return ListBranchesCore(ct);
    }

    /// <summary>Lists registered workspace bindings in ordinal root order. Reads state files and probes lease
    /// markers without creating a lease file or touching the recorded workspace roots.</summary>
    public IReadOnlyList<WorkspaceStatus> ListWorkspaces(CancellationToken ct = default)
    {
        using var access = Enter(ct);
        return ListWorkspacesCore(ct);
    }

    /// <summary>Observes one registered workspace, or null when no binding exists for the directory.</summary>
    public WorkspaceStatus? GetWorkspaceStatus(string directory, CancellationToken ct = default)
    {
        using var access = Enter(ct);
        string root = CheckRoot(directory);
        string state = WorkspaceFile(root, ".json");
        return File.Exists(state) ? ReadWorkspaceStatus(state, root) : null;
    }

    /// <summary>Read-only retention metadata for branches, pins, workspaces and generation manifests.
    /// Expired and truncated markers are reported, never written.</summary>
    public RetentionReport InspectRetention(CancellationToken ct = default)
    {
        using var access = Enter(ct);
        var graph = CollectRootGraph(ct);
        var issues = new List<StoreDiagnosticIssue>(graph.Issues);
        var scan = ScanGenerationDirectories(issues, ct);
        var generations = new List<GenerationRetention>();
        foreach (var id in scan.Manifests)
        {
            ct.ThrowIfCancellationRequested();
            bool reachable = graph.Reachable.TryGetValue(id, out var known);
            RevisionInfo? revision = known;
            string? error = null;
            if (!reachable)
            {
                try { revision = Info(ReadRevision(id)); }
                catch (Exception e) when (IsDiagnosticError(e))
                {
                    error = e.Message;
                    issues.Add(new("manifest", id.Value, e.Message));
                }
            }
            bool expired = revision?.DataReclaimed ?? File.Exists(ExpiredPath(id));
            var roots = graph.DirectRoots.TryGetValue(id, out var direct) ? direct : [];
            generations.Add(new(id, revision, graph.Pins.Contains(id), reachable, expired, roots, error));
        }
        return new(graph.Branches, graph.Pins, graph.Workspaces, generations, issues);
    }

    /// <summary>Read-only recovery metadata for queued or interrupted destruction, unfinished forks, stale
    /// bindings, interrupted staging and roots whose data is unavailable.</summary>
    public RecoveryReport InspectRecovery(CancellationToken ct = default)
    {
        using var access = Enter(ct);
        var graph = CollectRootGraph(ct);
        var issues = new List<StoreDiagnosticIssue>(graph.Issues);
        var reclaims = ReadReclaims(issues, ct);
        var scan = ScanGenerationDirectories(issues, ct);
        var incomplete = graph.Workspaces.Where(w => w.Incomplete).ToList();
        var stale = graph.Workspaces.Where(w => w.Root == null || w.Error != null || !w.RootPresent || w.RootIsLink ||
            w.IdentityMatches == false).ToList();
        var unavailable = new List<GenerationRoot>();
        foreach (var (id, roots) in graph.DirectRoots)
            if (!graph.Reachable.TryGetValue(id, out var info) || info.DataReclaimed) unavailable.AddRange(roots);
        unavailable.Sort(static (a, b) =>
        {
            int kind = a.Kind.CompareTo(b.Kind);
            return kind != 0 ? kind : string.CompareOrdinal(a.Name, b.Name);
        });
        return new(reclaims, incomplete, stale, scan.Staging, unavailable, issues);
    }

    private sealed record RootGraph(
        List<BranchStatus> Branches,
        List<GenerationId> Pins,
        List<WorkspaceStatus> Workspaces,
        Dictionary<GenerationId, List<GenerationRoot>> DirectRoots,
        Dictionary<GenerationId, RevisionInfo> Reachable,
        List<StoreDiagnosticIssue> Issues);

    private List<BranchStatus> ListBranchesCore(CancellationToken ct)
    {
        var result = new List<BranchStatus>();
        string directory = Path.Combine(Root, "heads");
        if (!Directory.Exists(directory)) return result;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            string key = Path.GetFileNameWithoutExtension(file);
            var errors = new List<string>();
            Pointer? pointer = null;
            try { pointer = Read<Pointer>(file); }
            catch (Exception e) when (IsDiagnosticError(e)) { errors.Add(e.Message); }
            if (pointer == null)
            {
                result.Add(new(key, default, null, false, errors.Count == 0 ? "Unreadable branch pointer." : string.Join("; ", errors)));
                continue;
            }
            string name = string.IsNullOrWhiteSpace(pointer.Name) ? key : pointer.Name;
            GenerationId head = pointer.Id;
            bool validId = true;
            try { _ = head.Key; }
            catch (InvalidDataException e) { validId = false; errors.Add(e.Message); }
            if (string.IsNullOrWhiteSpace(pointer.Name)) errors.Add("Branch pointer has no name.");
            else if (!string.Equals(Key(pointer.Name), key, StringComparison.Ordinal))
                errors.Add("Head file name does not match the branch name.");
            RevisionInfo? revision = null;
            if (validId)
            {
                try { revision = Info(ReadRevision(head)); }
                catch (Exception e) when (IsDiagnosticError(e)) { errors.Add(e.Message); }
            }
            bool pinned = false;
            if (validId)
            {
                try { pinned = File.Exists(PathIn("pins", head.Key + ".json")); }
                catch (InvalidDataException) { }
            }
            result.Add(new(name, head, revision, pinned, errors.Count == 0 ? null : string.Join("; ", errors)));
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return result;
    }

    private List<GenerationId> ListPinsCore(List<StoreDiagnosticIssue> issues, CancellationToken ct)
    {
        var result = new List<GenerationId>();
        string directory = Path.Combine(Root, "pins");
        if (!Directory.Exists(directory)) return result;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            string key = Path.GetFileNameWithoutExtension(file);
            try
            {
                var id = Read<GenerationId>(file);
                if (string.Equals(id.Key, key, StringComparison.Ordinal)) result.Add(id);
                else issues.Add(new("pin", key, "Pin file name does not match its generation identifier."));
            }
            catch (Exception e) when (IsDiagnosticError(e)) { issues.Add(new("pin", key, e.Message)); }
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return result;
    }

    private List<WorkspaceStatus> ListWorkspacesCore(CancellationToken ct)
    {
        var result = new List<WorkspaceStatus>();
        string directory = Path.Combine(Root, "workspaces");
        if (!Directory.Exists(directory)) return result;
        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            result.Add(ReadWorkspaceStatus(file, null));
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Root ?? "", b.Root ?? ""));
        return result;
    }

    private WorkspaceStatus ReadWorkspaceStatus(string stateFile, string? expectedRoot)
    {
        Binding? binding = null;
        string? failure = null;
        try { binding = Read<Binding>(stateFile); }
        catch (Exception e) when (IsDiagnosticError(e)) { failure = e.Message; }
        if (binding == null)
            return new WorkspaceStatus(null, false, default, default, false, false, false, null,
                WorkspaceLeaseState.Missing, null, null, failure ?? "Unreadable workspace binding.");
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(binding.Root))
        {
            errors.Add("Workspace binding has no root.");
            return new WorkspaceStatus(null, binding.Owned, binding.Base, binding.Current, binding.Incomplete,
                false, false, null, WorkspaceLeaseState.Missing, null, null, string.Join("; ", errors));
        }
        string root = binding.Root;
        if (!string.Equals(Path.GetFileName(WorkspaceFile(root, ".json")), Path.GetFileName(stateFile), StringComparison.Ordinal))
            errors.Add("Workspace state file name does not match its recorded root.");
        if (expectedRoot != null && !ReFS.PathComparer.Equals(root, expectedRoot))
            errors.Add("Workspace state does not describe the requested root.");
        bool present = false, link = false;
        try
        {
            var attributes = File.GetAttributes(root);
            present = true;
            link = attributes.HasFlag(FileAttributes.ReparsePoint);
            if (!link && !attributes.HasFlag(FileAttributes.Directory))
                errors.Add("Workspace root is not a directory.");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (IsDiagnosticError(e)) { errors.Add(e.Message); }
        bool? identity = null;
        if (present && !link && binding.Identity is { } recorded)
        {
            try
            {
                ReFS.NoLinks(root);
                if (Identity(root) is { } current) identity = current == recorded;
            }
            catch (Exception e) when (IsDiagnosticError(e)) { errors.Add(e.Message); }
        }
        var lease = WorkspaceLeaseState.Missing;
        try { lease = ProbeLease(WorkspaceFile(root, ".lease")); }
        catch (Exception e) when (IsDiagnosticError(e)) { errors.Add(e.Message); }
        RevisionInfo? baseRevision = TryReadInfo(binding.Base);
        RevisionInfo? currentRevision = binding.Current == binding.Base ? baseRevision : TryReadInfo(binding.Current);
        return new WorkspaceStatus(root, binding.Owned, binding.Base, binding.Current, binding.Incomplete, present, link,
            identity, lease, baseRevision, currentRevision, errors.Count == 0 ? null : string.Join("; ", errors));
    }

    private RevisionInfo? TryReadInfo(GenerationId id)
    {
        try
        {
            if (id.Value == null) return null;
            return Info(ReadRevision(id));
        }
        catch (Exception e) when (IsDiagnosticError(e)) { return null; }
    }

    private static WorkspaceLeaseState ProbeLease(string path)
    {
        try { ReFS.NoLinks(path); }
        catch (FileNotFoundException) { return WorkspaceLeaseState.Missing; }
        catch (DirectoryNotFoundException) { return WorkspaceLeaseState.Missing; }
        catch (Exception e) when (IsDiagnosticError(e)) { throw new IOException(e.Message, e); }
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return WorkspaceLeaseState.Idle;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return WorkspaceLeaseState.Missing; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return WorkspaceLeaseState.Active; }
    }

    private RootGraph CollectRootGraph(CancellationToken ct)
    {
        var issues = new List<StoreDiagnosticIssue>();
        var branches = ListBranchesCore(ct);
        foreach (var branch in branches)
            if (branch.Error != null && branch.Revision != null)
                issues.Add(new("branch-pointer", branch.Name, branch.Error));
        var pins = ListPinsCore(issues, ct);
        var workspaces = ListWorkspacesCore(ct);
        foreach (var workspace in workspaces)
            if (workspace.Root == null || workspace.Error != null)
                issues.Add(new("workspace", workspace.Root ?? "?", workspace.Error ?? "Unreadable workspace binding."));
        var direct = new Dictionary<GenerationId, List<GenerationRoot>>();
        void Reference(GenerationId id, GenerationRoot root)
        {
            if (id.Value == null || !Guid.TryParseExact(id.Value, "N", out _))
            {
                issues.Add(new("root", root.Name, "Retention root has no valid generation identifier."));
                return;
            }
            if (!direct.TryGetValue(id, out var list)) direct[id] = list = [];
            list.Add(root);
        }
        foreach (var branch in branches) Reference(branch.Head, new(GenerationRootKind.Head, branch.Name));
        foreach (var pin in pins) Reference(pin, new(GenerationRootKind.Pin, pin.Value));
        foreach (var workspace in workspaces)
        {
            if (workspace.Root == null) continue;
            Reference(workspace.Base, new(GenerationRootKind.WorkspaceBase, workspace.Root));
            Reference(workspace.Current, new(GenerationRootKind.WorkspaceCurrent, workspace.Root));
        }
        var reachable = new Dictionary<GenerationId, RevisionInfo>();
        var seen = new HashSet<GenerationId>();
        var pending = new Queue<GenerationId>();
        foreach (var id in direct.Keys) if (seen.Add(id)) pending.Enqueue(id);
        while (pending.TryDequeue(out var id))
        {
            ct.ThrowIfCancellationRequested();
            RevisionInfo info;
            try { info = Info(ReadRevision(id)); }
            catch (Exception e) when (IsDiagnosticError(e))
            {
                issues.Add(new("generation", id.Value, "Referenced generation cannot be read: " + e.Message));
                continue;
            }
            reachable.Add(id, info);
            if (direct.ContainsKey(id) && info.DataReclaimed)
                issues.Add(new("reclaimed-root", id.Value, "A live root references a generation whose data was reclaimed."));
            foreach (var parent in info.LogicalParents) if (seen.Add(parent)) pending.Enqueue(parent);
            if (info.StorageParent is { } storage && seen.Add(storage)) pending.Enqueue(storage);
        }
        foreach (var (id, info) in reachable)
            if (info.StorageParent is { } parent && reachable.TryGetValue(parent, out var upstream) && upstream.Depth != info.Depth - 1)
                issues.Add(new("chain", id.Value, "Storage parent depth does not precede the child depth."));
        var color = new Dictionary<GenerationId, int>();
        foreach (var start in reachable.Keys)
        {
            ct.ThrowIfCancellationRequested();
            if (color.TryGetValue(start, out int initial) && initial != 0) continue;
            var stack = new Stack<(GenerationId Id, int Next)>();
            stack.Push((start, 0));
            color[start] = 1;
            while (stack.Count > 0)
            {
                var (node, next) = stack.Pop();
                var parents = reachable[node].LogicalParents;
                if (next < parents.Count)
                {
                    stack.Push((node, next + 1));
                    var parent = parents[next];
                    int state = color.GetValueOrDefault(parent);
                    if (state == 1) issues.Add(new("cycle", node.Value, "Logical parents form a cycle through " + parent.Value));
                    else if (state == 0 && reachable.ContainsKey(parent))
                    {
                        color[parent] = 1;
                        stack.Push((parent, 0));
                    }
                }
                else color[node] = 2;
            }
        }
        return new(branches, pins, workspaces, direct, reachable, issues);
    }

    private (List<GenerationId> Manifests, List<GenerationId> Staging) ScanGenerationDirectories(
        List<StoreDiagnosticIssue> issues, CancellationToken ct)
    {
        var manifests = new List<GenerationId>();
        var staging = new List<GenerationId>();
        string directory = Path.Combine(Root, "generations");
        if (!Directory.Exists(directory)) return (manifests, staging);
        foreach (string path in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception e) when (IsDiagnosticError(e))
            {
                issues.Add(new("generations-entry", name, e.Message));
                continue;
            }
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
            {
                issues.Add(new("generations-entry", name, "Unexpected non-directory or reparse point entry under generations."));
                continue;
            }
            bool staged = name.EndsWith(".building", StringComparison.Ordinal);
            string identifier = staged ? name[..^9] : name;
            if (!Guid.TryParseExact(identifier, "N", out _))
            {
                issues.Add(new("generations-entry", name, "Unexpected entry name under generations."));
                continue;
            }
            if (staged)
            {
                staging.Add(new GenerationId(identifier));
                continue;
            }
            try
            {
                ReFS.NoLinks(path);
                if (File.Exists(Path.Combine(path, "manifest.bin"))) manifests.Add(new GenerationId(name));
            }
            catch (Exception e) when (IsDiagnosticError(e)) { issues.Add(new("generations-entry", name, e.Message)); }
        }
        manifests.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        staging.Sort(static (a, b) => string.CompareOrdinal(a.Value, b.Value));
        return (manifests, staging);
    }

    private List<ReclaimStatus> ReadReclaims(List<StoreDiagnosticIssue> issues, CancellationToken ct)
    {
        var result = new List<ReclaimStatus>();
        string trash = Trash;
        if (!Directory.Exists(trash)) return result;
        try { ReFS.NoLinks(trash); }
        catch (Exception e) when (IsDiagnosticError(e))
        {
            issues.Add(new("reclaims", "reclaims", e.Message));
            return result;
        }
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(trash))
        {
            string name = Path.GetFileName(file);
            if (name.EndsWith(".json", StringComparison.Ordinal)) names.Add(name[..^5]);
            else if (name.EndsWith(".pending", StringComparison.Ordinal)) names.Add(name[..^8]);
            else issues.Add(new("reclaims", name, "Unexpected file under reclaims."));
        }
        foreach (string name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(name, "N", out _))
            {
                issues.Add(new("reclaims", name, "Invalid reclaim record name."));
                continue;
            }
            string committed = Path.Combine(trash, name + ".json");
            string pending = Path.Combine(trash, name + ".pending");
            bool committedExists = File.Exists(committed), pendingExists = File.Exists(pending);
            if (committedExists && pendingExists) issues.Add(new("reclaims", name, "Both .json and .pending records exist."));
            string record = committedExists ? committed : pending;
            Intent intent;
            try { intent = Read<Intent>(record); }
            catch (Exception e) when (IsDiagnosticError(e))
            {
                issues.Add(new("reclaims", name, e.Message));
                continue;
            }
            bool present = false;
            bool? matches = null;
            try
            {
                var attributes = File.GetAttributes(Path.Combine(trash, name));
                if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
                    issues.Add(new("reclaims", name, "Reclaim target exists but is not a plain directory."));
                else
                {
                    present = true;
                    if (intent.Identity != Guid.Empty)
                    {
                        ReFS.NoLinks(Path.Combine(trash, name));
                        if (Identity(Path.Combine(trash, name)) is { } actual) matches = actual == intent.Identity;
                    }
                    if (matches == false)
                        issues.Add(new("reclaim-identity", name, "Reclaim target identity differs from the recorded intent."));
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (IsDiagnosticError(e)) { issues.Add(new("reclaims", name, e.Message)); }
            result.Add(new(name, intent.Root, intent.Identity, intent.Bytes, intent.Failure, pendingExists, present, matches));
        }
        return result;
    }
}
