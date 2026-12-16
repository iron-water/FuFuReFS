namespace FuFuReFS.Store;

internal sealed record MergeSessionView(GenerationId Baseline, MergePlan Plan, IReadOnlyDictionary<string, MergeSessionResolution> Resolutions);

public sealed partial class MergeRules
{
    // Literal paths only. A resolution is never parsed as a glob, even on Unix.
    internal IReadOnlyDictionary<string, MergeSessionResolution>? Decisions { get; init; }
    internal MergeSessionResolution? Decision(string path) => Decisions?.GetValueOrDefault(path);
}

public sealed partial class SnapshotStore
{
    private static MergeRules SessionRules(MergeRules rules, IReadOnlyDictionary<string, MergeSessionResolution> resolutions,
        Func<MergeInput, MergeOutput>? merger) => new(rules.Rules)
    {
        AuditMetadata = rules.AuditMetadata,
        MaxContentBytes = rules.MaxContentBytes,
        ContentMerger = merger,
        Decisions = resolutions.ToDictionary(x => x.Key, x => x.Value, ReFS.PathComparer)
    };

    // Reuse the actual merge path (including identity normalization, guards and ancestor checks).
    // Replanning after a directory resolution is essential: its children can change classification.
    internal MergeSessionView PlanMergeSession(string source, string destination, GenerationId expectedHead,
        GenerationId expectedSource, MergeRules rules, IReadOnlyDictionary<string, MergeSessionResolution> resolutions,
        CancellationToken ct)
    {
        using var access = Enter(ct);
        var observed = Head(destination);
        if (observed != expectedHead) throw MergeSession.Stale(destination, expectedHead, observed);
        var incoming = Head(source);
        if (incoming != expectedSource) throw MergeSession.Stale(source, expectedSource, incoming);
        EnsureAvailable(incoming);
        EnsureAvailable(observed);
        var right = ReadSnapshot(incoming, ct);
        var left = observed == incoming ? right : ReadSnapshot(observed, ct);
        if (left.PolicyVersion != Options.PolicyVersion || right.PolicyVersion != Options.PolicyVersion)
            throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        var baseline = incoming == observed || right.Parents.Contains(observed) ? observed :
            left.Parents.Contains(incoming) ? incoming : MergeBase(observed, incoming, ct);
        bool shortcut = baseline == incoming || baseline == observed && rules.Count == 0;
        if (shortcut && baseline != incoming && (right.FileCount > Options.MaxFiles || right.Bytes > Options.MaxLogicalBytes))
            throw new NotSupportedException("Merged tree exceeds configured store limits.");
        MergePlan Classify(MergeRules table) => shortcut ? new MergePlan([]) :
            Plan(baseline, Load(baseline), LoadAvailable(observed), LoadAvailable(incoming), table, ct);
        var plain = new MergeRules(rules.Rules) { MaxContentBytes = rules.MaxContentBytes, ContentMerger = _ => MergeOutput.Conflict };
        var plan = Classify(plain);
        if (resolutions.Count > 0)
        {
            foreach (string path in resolutions.Keys)
                if (plan.GetEntry(path)?.Strategy is not (MergeStrategy.Conflict or MergeStrategy.ContentMerge))
                    throw new InvalidDataException("A session may only resolve a conflict or pending content merge: " + path);
            plan = Classify(SessionRules(rules, resolutions, plain.ContentMerger));
        }
        return new(baseline, plan, resolutions);
    }

    internal PublishResult PublishMergeSession(string source, string destination, GenerationId expectedHead,
        GenerationId expectedSource, MergeRules rules, IReadOnlyDictionary<string, MergeSessionResolution> resolutions,
        Func<MergeInput, MergeOutput>? contentMerger, CancellationToken ct) =>
        MergeBranches(source, destination, expectedHead, SessionRules(rules, resolutions, contentMerger), ct, expectedSource);
}
