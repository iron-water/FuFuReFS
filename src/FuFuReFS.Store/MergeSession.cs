using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuReFS.Store;

/// <summary>How one conflict of a <see cref="MergeSession"/> is resolved.</summary>
public enum MergeSessionAction
{
    /// <summary>Keep our entry at the path, or delete the path when we have none.</summary>
    Ours,

    /// <summary>Take their entry at the path, or delete the path when they have none.</summary>
    Theirs,

    /// <summary>Write explicit bytes as one regular file at the path, replacing whatever either side holds.</summary>
    Content,
}

/// <summary>Lifecycle of a <see cref="MergeSession"/>.</summary>
public enum MergeSessionStatus
{
    /// <summary>Resolutions can be recorded and the session can be applied.</summary>
    Open,

    /// <summary>The session published its merge; it accepts no further work.</summary>
    Applied,

    /// <summary>The session was abandoned; it published nothing and accepts no further work.</summary>
    Abandoned,
}

/// <summary>One unresolved conflict of a <see cref="MergeSession"/>, in ordinal path order with base, ours and theirs for context.</summary>
public sealed record MergeSessionConflict(string RelativePath, string? Detail, TreeEntry? Base, TreeEntry? Ours, TreeEntry? Theirs);

/// <summary>
/// The resolution recorded for one conflict path. <see cref="MergeSessionAction.Ours"/> and
/// <see cref="MergeSessionAction.Theirs"/> name the side that wins, and a missing winning side deletes the path.
/// <see cref="MergeSessionAction.Content"/> writes explicit bytes: they are base64 in the serialized state,
/// <see cref="Length"/> and <see cref="Sha256"/> record the bytes the resolution was created with, and publication
/// verifies the digest again before those bytes reach a generation.
/// </summary>
public sealed record MergeSessionResolution(string Path, MergeSessionAction Action, string? Sha256 = null, long Length = 0)
{
    /// <summary>Explicit bytes of a <see cref="MergeSessionAction.Content"/> resolution; null for a side resolution.</summary>
    public byte[]? Content { get; init; }
}

/// <summary>
/// Serializable state of a <see cref="MergeSession"/>, bound to the two branch tips it was opened against. It holds
/// declarative rules and resolutions only, never an executable delegate: the content merger is supplied again
/// when a restored session is applied.
/// </summary>
public sealed record MergeSessionState
{
    /// <summary>Highest state version this build writes and reads.</summary>
    public const int CurrentVersion = 1;

    /// <summary>State format version this record was written with.</summary>
    public int Version { get; init; } = CurrentVersion;

    /// <summary>Source branch (theirs) the session reads from.</summary>
    public string Source { get; init; } = "";

    /// <summary>Destination branch (ours) the session publishes to.</summary>
    public string Destination { get; init; } = "";

    /// <summary>Destination tip the session was opened at; every operation re-verifies it.</summary>
    public GenerationId Head { get; init; }

    /// <summary>Source tip the session was opened at; every operation re-verifies it.</summary>
    public GenerationId SourceHead { get; init; }

    /// <summary>Merge base the session planned against; a restore rejects a state that disagrees with it.</summary>
    public GenerationId Baseline { get; init; }

    /// <summary>Declarative path rules in matching order.</summary>
    public MergeRule[] Rules { get; init; } = [];

    /// <summary>Per-input bound of the rules, kept with the rules because it decides which paths are conflicts.</summary>
    public long MaxContentBytes { get; init; } = 8L * 1024 * 1024;

    /// <summary>Optional audit metadata of the rules, carried verbatim and never interpreted.</summary>
    public CommitMetadata? AuditMetadata { get; init; }

    /// <summary>Recorded conflict resolutions, ordered by path.</summary>
    public MergeSessionResolution[] Resolutions { get; init; } = [];
}

/// <summary>
/// One structured merge of a source branch into a destination branch, bound to both tips, in which conflicts are
/// resolved one at a time and nothing is published while anything is unresolved.
/// </summary>
/// <remarks>
/// A session plans the same three-way classification as <see cref="SnapshotStore.MergeBranches"/> and
/// <see cref="MergeRules"/>, with one addition: a resolution names one literal tree path and decides only that
/// path. Resolutions are never turned into rules, so they cannot act as globs and cannot cover a sibling, a subtree
/// or a path the rules already decided. Explicit decisions are available for conflicts and pending content merges,
/// including a merge declined by the callback.
/// <para>
/// Every operation re-verifies both bound tips (<see cref="Head"/> and <see cref="SourceHead"/>) and recomputes the
/// classification from the store, so a moved tip, a changed path policy or reclaimed data fails closed instead of
/// publishing something stale. <see cref="Apply"/> keeps the compare-and-swap of <c>MergeBranches(expectedHead,
/// expectedSource)</c>: it re-checks both tips under the branch locks before moving the destination pointer, and it
/// publishes nothing while a conflict remains or a content merger declines a path.
/// </para>
/// <para>
/// The session keeps declarative rules only: the rule list, <see cref="MergeRules.MaxContentBytes"/> and
/// <see cref="MergeRules.AuditMetadata"/> travel with the session, while <see cref="MergeRules.ContentMerger"/> is
/// never stored. Pass the merger (for example a text merge callback) to <see cref="Apply"/> and pass it again after
/// <see cref="Restore(SnapshotStore, MergeSessionState, CancellationToken)"/>. A session can be exported between
/// resolutions and resumed later, abandoned without publishing anything, and retried after a failed publication.
/// </para>
/// <para>
/// A session is mutable and not thread-safe. Only one session publishes a merge: a second publication loses the
/// compare-and-swap and reports the observed head, like any other stale branch expectation.
/// </para>
/// </remarks>
public sealed class MergeSession
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SnapshotStore store;
    private readonly string source;
    private readonly string destination;
    private readonly GenerationId head;
    private readonly GenerationId sourceHead;
    private readonly MergeRules rules;
    private readonly Dictionary<string, MergeSessionResolution> resolutions;
    private MergeSessionView view;
    private MergeSessionStatus status = MergeSessionStatus.Open;
    private MergeSessionConflict[] conflicts;
    private string[] pending;
    private string[] contentMerges;

    private MergeSession(SnapshotStore store, string source, string destination, GenerationId head, GenerationId sourceHead,
        MergeRules rules, Dictionary<string, MergeSessionResolution> resolutions, MergeSessionView view)
    {
        this.store = store;
        this.source = source;
        this.destination = destination;
        this.head = head;
        this.sourceHead = sourceHead;
        this.rules = rules;
        this.resolutions = resolutions;
        this.view = view;
        conflicts = ConflictsOf(view);
        pending = [.. conflicts.Select(c => c.RelativePath)];
        contentMerges = ContentMergesOf(view);
    }

    /// <summary>Source branch (theirs) this session reads from.</summary>
    public string Source => source;

    /// <summary>Destination branch (ours) this session publishes to.</summary>
    public string Destination => destination;

    /// <summary>Destination tip this session is bound to; publication fails while the branch is elsewhere.</summary>
    public GenerationId Head => head;

    /// <summary>Source tip this session is bound to; publication fails while the branch is elsewhere.</summary>
    public GenerationId SourceHead => sourceHead;

    /// <summary>Merge base the classification was computed against.</summary>
    public GenerationId Baseline => view.Baseline;

    /// <summary>Declarative rules of the session: patterns, <see cref="MergeRules.MaxContentBytes"/> and
    /// <see cref="MergeRules.AuditMetadata"/>. <see cref="MergeRules.ContentMerger"/> is always null.</summary>
    public MergeRules Rules => Declarative(rules);

    /// <summary>
    /// Current classification with the recorded resolutions folded in. Resolved paths report the side or
    /// <see cref="MergeStrategy.ContentMerge"/> for explicit content; unresolved conflicts report
    /// <see cref="MergeStrategy.Conflict"/>. A fast-forward or no-op session has an empty plan.
    /// </summary>
    public MergePlan Plan => view.Plan;

    /// <summary>Whether the session is open, published its merge, or was abandoned without publishing.</summary>
    public MergeSessionStatus Status => status;

    /// <summary>Conflicts that still need an explicit resolution, in ordinal path order.</summary>
    public IReadOnlyList<MergeSessionConflict> Conflicts => conflicts;

    /// <summary>Paths of <see cref="Conflicts"/>, the work that still blocks publication.</summary>
    public IReadOnlyList<string> Pending => pending;

    /// <summary>
    /// Paths a rule merges by content. They need no explicit resolution, but <see cref="Apply"/> must be given a
    /// content merger, otherwise those paths are reported as conflicts and nothing is published.
    /// </summary>
    public IReadOnlyList<string> ContentMerges => contentMerges;

    /// <summary>Recorded resolutions in ordinal path order.</summary>
    public IReadOnlyList<MergeSessionResolution> Resolutions => [.. resolutions.Values.OrderBy(r => r.Path, StringComparer.Ordinal).Select(Copy)];

    /// <summary>
    /// Opens a session for merging <paramref name="source"/> into <paramref name="destination"/> at the two given
    /// tips. Both tips are required and verified: a branch that is not exactly at its expected generation fails
    /// the call, so a session never plans against a generation the caller did not review.
    /// </summary>
    public static MergeSession Open(SnapshotStore store, string source, string destination, GenerationId expectedHead,
        GenerationId expectedSource, MergeRules? rules = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var declarative = Declarative(rules);
        var resolutions = new Dictionary<string, MergeSessionResolution>(MergePlanner.PathComparer);
        var view = store.PlanMergeSession(source, destination, expectedHead, expectedSource, declarative, resolutions, ct);
        return new MergeSession(store, source, destination, expectedHead, expectedSource, declarative, resolutions, view);
    }

    /// <summary>
    /// Restores a session from exported state. Both bound tips and the recorded merge base are verified against
    /// the store, every recorded resolution is replayed, and a state that names a path which is not a conflict, a
    /// duplicate, an unknown action or content that does not match its digest is rejected.
    /// </summary>
    public static MergeSession Restore(SnapshotStore store, MergeSessionState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(state);
        Validate(state);
        var rules = FromState(state);
        var resolutions = new Dictionary<string, MergeSessionResolution>(MergePlanner.PathComparer);
        foreach (var resolution in state.Resolutions) resolutions.Add(resolution.Path, Copy(resolution));
        var view = store.PlanMergeSession(state.Source, state.Destination, state.Head, state.SourceHead, rules, resolutions, ct);
        if (view.Baseline != state.Baseline)
            throw new InvalidDataException("Merge session baseline does not match the recorded baseline.");
        return new MergeSession(store, state.Source, state.Destination, state.Head, state.SourceHead, rules, resolutions, view);
    }

    /// <summary>Restores a session from a state written by <see cref="Save"/>.</summary>
    public static MergeSession Restore(SnapshotStore store, Stream source, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Restore(store, LoadState(source), ct);
    }

    /// <summary>Reads and validates a serialized session state.</summary>
    public static MergeSessionState LoadState(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var state = JsonSerializer.Deserialize<MergeSessionState>(source, JsonOptions)
            ?? throw new InvalidDataException("Empty merge session state.");
        Validate(state);
        return state;
    }

    /// <summary>
    /// Resolves the conflict at one literal path with a side. The path must be an unresolved conflict of the
    /// current classification and the resolution has to take effect: a resolution that the merged tree cannot
    /// hold (for example a subtree entry below a path resolved to a file) is rejected and not recorded.
    /// </summary>
    public MergeSession Resolve(string path, MergeSessionAction action, CancellationToken ct = default)
    {
        RequireOpen();
        if (!Enum.IsDefined(action)) throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown merge session action.");
        if (action == MergeSessionAction.Content)
            throw new ArgumentException("Use ResolveContent to resolve a path with explicit content.", nameof(action));
        return Record(new MergeSessionResolution(SessionPath(path, nameof(path)), action), ct);
    }

    /// <summary>
    /// Resolves the conflict at one literal path with explicit bytes, published as one regular file.
    /// <see cref="MergeRules.MaxContentBytes"/> bounds the bytes.
    /// </summary>
    public MergeSession ResolveContent(string path, ReadOnlySpan<byte> content, CancellationToken ct = default)
    {
        RequireOpen();
        string key = SessionPath(path, nameof(path));
        if (content.Length > rules.MaxContentBytes)
            throw new ArgumentOutOfRangeException(nameof(content), content.Length, "Explicit content exceeds MergeRules.MaxContentBytes.");
        byte[] bytes = content.ToArray();
        var resolution = new MergeSessionResolution(key, MergeSessionAction.Content, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length)
        {
            Content = bytes,
        };
        return Record(resolution, ct);
    }

    /// <summary>Drops the recorded resolution of one path so the conflict is pending again.</summary>
    public MergeSession Unresolve(string path, CancellationToken ct = default)
    {
        RequireOpen();
        string key = SessionPath(path, nameof(path));
        if (!resolutions.Remove(key, out var previous)) throw new InvalidOperationException("Path is not resolved: " + key + ".");
        try { Adopt(store.PlanMergeSession(source, destination, head, sourceHead, rules, resolutions, ct)); }
        catch
        {
            resolutions[key] = previous;
            throw;
        }
        return this;
    }

    /// <summary>Drops every recorded resolution, leaving the session open at its bound tips.</summary>
    public MergeSession Reset(CancellationToken ct = default)
    {
        RequireOpen();
        if (resolutions.Count == 0) return this;
        var saved = new Dictionary<string, MergeSessionResolution>(resolutions, MergePlanner.PathComparer);
        resolutions.Clear();
        try { Adopt(store.PlanMergeSession(source, destination, head, sourceHead, rules, resolutions, ct)); }
        catch
        {
            foreach (var (path, resolution) in saved) resolutions[path] = resolution;
            throw;
        }
        return this;
    }

    /// <summary>
    /// Abandons the session: nothing is written to the store and no further resolution, export or publication is
    /// accepted. The recorded resolutions stay readable for a report, but they can no longer be applied.
    /// </summary>
    public void Abandon()
    {
        if (status == MergeSessionStatus.Applied) throw new InvalidOperationException("The merge session was already applied.");
        status = MergeSessionStatus.Abandoned;
    }

    /// <summary>
    /// Publishes the merge when the session is fully resolved. Nothing is published while a conflict remains, while
    /// a rule-driven content merge has no <paramref name="contentMerger"/>, while the content merger declines a
    /// path, or while either bound tip moved; the returned result reports the observed head and the plan that was
    /// used, and the session stays open so the work can be continued, exported or retried.
    /// </summary>
    public PublishResult Apply(Func<MergeInput, MergeOutput>? contentMerger = null, CancellationToken ct = default)
    {
        RequireOpen();
        var result = store.PublishMergeSession(source, destination, head, sourceHead, rules, resolutions, contentMerger, ct);
        if (result.Published) status = MergeSessionStatus.Applied;
        else if (contentMerger != null && result.Plan is { HasConflicts: true } failed) Adopt(view with { Plan = failed });
        return result;
    }

    /// <summary>Exports the declarative state of an open session, bound to both tips. Delegates are never included.</summary>
    public MergeSessionState Export()
    {
        RequireOpen();
        return new MergeSessionState
        {
            Source = source,
            Destination = destination,
            Head = head,
            SourceHead = sourceHead,
            Baseline = view.Baseline,
            Rules = [.. rules.Rules],
            MaxContentBytes = rules.MaxContentBytes,
            AuditMetadata = rules.AuditMetadata,
            Resolutions = [.. resolutions.Values.OrderBy(r => r.Path, StringComparer.Ordinal).Select(Copy)],
        };
    }

    /// <summary>Writes <see cref="Export"/> as JSON to <paramref name="destination"/>.</summary>
    public void Save(Stream destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        JsonSerializer.Serialize(destination, Export(), JsonOptions);
    }

    internal static InvalidOperationException Stale(string branch, GenerationId expected, GenerationId observed) =>
        new($"Branch '{branch}' is at {observed}, not the expected {expected}. Reopen the merge session against the current tips.");

    private MergeSession Record(MergeSessionResolution resolution, CancellationToken ct)
    {
        string path = resolution.Path;
        var current = view.Plan.GetEntry(path);
        if (current is null) throw new InvalidOperationException("Path is not part of the merge: " + path + ".");
        if (resolutions.ContainsKey(path) || current.Strategy is not (MergeStrategy.Conflict or MergeStrategy.ContentMerge))
            throw new InvalidOperationException(resolutions.ContainsKey(path)
                ? "Path is already resolved: " + path + ". Unresolve it first."
                : "Path is not a conflict: " + path + ".");
        bool existed = resolutions.TryGetValue(path, out var previous);
        resolutions[path] = resolution;
        bool committed = false;
        try
        {
            var updated = store.PlanMergeSession(source, destination, head, sourceHead, rules, resolutions, ct);
            var applied = updated.Plan.GetEntry(path);
            if (applied is null || applied.Strategy == MergeStrategy.Conflict)
                throw new InvalidOperationException("Resolution for '" + path + "' has no effect: " +
                    (applied?.Detail ?? "the path is not part of the merge") + ".");
            Adopt(updated);
            committed = true;
        }
        catch (InvalidDataException e)
        {
            throw new InvalidOperationException("Resolution for '" + path + "' cannot be applied: " + e.Message, e);
        }
        finally
        {
            if (!committed)
            {
                if (existed) resolutions[path] = previous!;
                else resolutions.Remove(path);
            }
        }
        return this;
    }

    private void Adopt(MergeSessionView next)
    {
        view = next;
        conflicts = ConflictsOf(next);
        pending = [.. conflicts.Select(c => c.RelativePath)];
        contentMerges = ContentMergesOf(next);
    }

    private static MergeSessionConflict[] ConflictsOf(MergeSessionView view) =>
        [.. view.Plan.Entries.Where(e => e.Strategy == MergeStrategy.Conflict)
            .Select(e => new MergeSessionConflict(e.RelativePath, e.Detail, e.Base, e.Ours, e.Theirs))];

    private static string[] ContentMergesOf(MergeSessionView view) =>
        [.. view.Plan.Entries.Where(e => e.Strategy == MergeStrategy.ContentMerge && !view.Resolutions.ContainsKey(e.RelativePath)).Select(e => e.RelativePath)];

    private void RequireOpen()
    {
        if (status == MergeSessionStatus.Abandoned) throw new InvalidOperationException("The merge session was abandoned.");
        if (status == MergeSessionStatus.Applied) throw new InvalidOperationException("The merge session was already applied.");
    }

    // Sessions store declarative rules only: the content merger is an apply-time callback and is never kept.
    private static MergeRules Declarative(MergeRules? rules)
    {
        var copy = rules == null ? new MergeRules() : new MergeRules(rules.Rules);
        if (rules != null)
        {
            copy.MaxContentBytes = rules.MaxContentBytes;
            copy.AuditMetadata = rules.AuditMetadata;
        }
        return copy;
    }

    private static MergeRules FromState(MergeSessionState state)
    {
        try { return new MergeRules(state.Rules) { MaxContentBytes = state.MaxContentBytes, AuditMetadata = state.AuditMetadata }; }
        catch (ArgumentException e) { throw new InvalidDataException("Invalid merge session rules: " + e.Message, e); }
    }

    private static void Validate(MergeSessionState state)
    {
        if (state.Version != MergeSessionState.CurrentVersion)
            throw new InvalidDataException("Unsupported merge session state version: " + state.Version);
        if (string.IsNullOrWhiteSpace(state.Source) || string.IsNullOrWhiteSpace(state.Destination))
            throw new InvalidDataException("Merge session state must name both branches.");
        _ = state.Head.Key;
        _ = state.SourceHead.Key;
        _ = state.Baseline.Key;
        if (state.MaxContentBytes < 0) throw new InvalidDataException("Merge session MaxContentBytes must not be negative.");
        _ = CommitMetadata.Stored(state.AuditMetadata);
        if (state.Rules is null || state.Rules.Any(r => r is null)) throw new InvalidDataException("Invalid merge session rules.");
        if (state.Resolutions is null || state.Resolutions.Any(r => r is null)) throw new InvalidDataException("Invalid merge session resolutions.");
        var seen = new HashSet<string>(MergePlanner.PathComparer);
        foreach (var resolution in state.Resolutions)
        {
            if (!Enum.IsDefined(resolution.Action))
                throw new InvalidDataException("Unknown merge session action: " + resolution.Action);
            if (!TryCanonical(resolution.Path, out string canonical) || canonical != resolution.Path)
                throw new InvalidDataException("Merge session paths must be literal canonical tree paths: " + resolution.Path);
            if (!seen.Add(resolution.Path))
                throw new InvalidDataException("Duplicate merge session resolution: " + resolution.Path);
            if (resolution.Action != MergeSessionAction.Content)
            {
                if (resolution.Content != null || resolution.Sha256 != null || resolution.Length != 0)
                    throw new InvalidDataException("A side resolution carries no content: " + resolution.Path);
                continue;
            }
            byte[] content = resolution.Content ?? throw new InvalidDataException("Explicit content is missing: " + resolution.Path);
            if (content.Length != resolution.Length ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(content)), resolution.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Explicit content does not match its recorded digest: " + resolution.Path);
            if (content.Length > state.MaxContentBytes)
                throw new InvalidDataException("Explicit content exceeds MergeRules.MaxContentBytes: " + resolution.Path);
        }
    }

    private static MergeSessionResolution Copy(MergeSessionResolution resolution) =>
        resolution.Content is { } content ? resolution with { Content = content.ToArray() } : resolution;

    // Session paths name one tree entry literally. Glob metacharacters are rejected so a resolution can never be
    // read as a pattern: rules own patterns, resolutions own exact paths.
    private static bool TryCanonical(string? path, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(path) || path.Contains('*') || path.Contains('?')) return false;
        try { canonical = ReFS.CheckedRelative(path); return true; }
        catch (ArgumentException) { return false; }
    }

    private static string SessionPath(string? path, string parameter)
    {
        if (!TryCanonical(path, out string canonical))
            throw new ArgumentException("Merge session paths must be literal relative tree paths: " + path, parameter);
        return canonical;
    }
}
