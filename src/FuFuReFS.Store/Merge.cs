#nullable enable

using System;
using System.Collections.Generic;
using System.IO;

namespace FuFuReFS.Store;

/// <summary>
/// Resolution for one path of a three-way merge. <see cref="Ours"/> and <see cref="Theirs"/> name the side whose
/// entry wins, so a winning side that is absent deletes the path. A path that neither side changed reports
/// <see cref="Ours"/> as well: unchanged paths are planned explicitly, never inferred from a missing entry.
/// <see cref="LastWriterWins"/>, <see cref="ContentMerge"/>, <see cref="Regenerate"/> and <see cref="Conflict"/> are
/// the rule inputs; the planner resolves <see cref="LastWriterWins"/> into one of the two sides and emits the other
/// three when the merge needs work beyond copying an entry.
/// </summary>
public enum MergeStrategy
{
    /// <summary>Keep our entry, or delete the path when we have none.</summary>
    Ours,

    /// <summary>Take their entry, or delete the path when they have none.</summary>
    Theirs,

    /// <summary>Rule input: the side with the newer write time wins. The planner reports <see cref="Ours"/> or <see cref="Theirs"/>.</summary>
    LastWriterWins,

    /// <summary>Both sides changed the same regular file; the merged content comes from <see cref="MergeRules.ContentMerger"/>.</summary>
    ContentMerge,

    /// <summary>The path is a generated artifact that must be rebuilt from the merged tree instead of merged.</summary>
    Regenerate,

    /// <summary>The sides cannot be combined automatically; the caller or a person has to resolve the path.</summary>
    Conflict,
}

/// <summary>Borrowed read-only streams and a forward-only sink, valid only during the callback.
/// Base is null for two independent additions. The callback must not close the supplied streams.</summary>
public sealed record MergeInput(string RelativePath, Stream? Base, Stream Ours, Stream Theirs, Stream Output,
    CancellationToken CancellationToken = default);

/// <summary>Written accepts the bytes already written to Output, including a zero-length file.</summary>
public enum MergeOutput { Conflict, Written, Delete }

/// <summary>One ordered path-glob rule.</summary>
public sealed record MergeRule(string Pattern, MergeStrategy Strategy);

/// <summary>
/// Ordered path globs and the optional content merger of a three-way merge. The first rule whose pattern matches a
/// path decides that path and its subtree. Patterns use '/' or '\' separators, '?' matches one character, '*' matches
/// a run inside one segment and a standalone '**' spans any number of segments; a pattern that matches a directory
/// also covers everything below it. Matching is case-insensitive on Windows, like the rest of the store. Rules are
/// declarative: they never read or write files.
/// </summary>
public sealed partial class MergeRules
{
    private readonly List<MergeRule> rules = [];
    private readonly List<PathPattern> patterns = [];

    /// <summary>Creates an empty rule table that merges with defaults only.</summary>
    public MergeRules()
    {
    }

    /// <summary>Creates a rule table, keeping the order in which rules are listed.</summary>
    public MergeRules(IEnumerable<MergeRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        foreach (var rule in rules) Add(rule);
    }

    /// <summary>Rules in matching order; the first match wins.</summary>
    public IReadOnlyList<MergeRule> Rules => rules;

    /// <summary>
    /// Supplies merged content for paths whose strategy is <see cref="MergeStrategy.ContentMerge"/>. Store planning
    /// checks the inputs first. Publication invokes the callback only after all planning conflicts are resolved.
    /// </summary>
    public Func<MergeInput, MergeOutput>? ContentMerger { get; set; }

    private long maxContentBytes = 8L * 1024 * 1024;
    /// <summary>Per-input and output bound for content merges. Zero accepts only empty files.</summary>
    public long MaxContentBytes
    {
        get => maxContentBytes;
        set { ArgumentOutOfRangeException.ThrowIfNegative(value); maxContentBytes = value; }
    }

    internal int Count => patterns.Count;

    /// <summary>Appends a rule; later rules never override an earlier match.</summary>
    public MergeRules Add(string pattern, MergeStrategy strategy) => Add(new MergeRule(pattern, strategy));

    /// <summary>Appends a rule after validating its pattern and strategy.</summary>
    public MergeRules Add(MergeRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (!Enum.IsDefined(rule.Strategy)) throw new ArgumentOutOfRangeException(nameof(rule), rule.Strategy, "Unknown merge strategy.");
        patterns.Add(PathPattern.Parse(rule.Pattern, nameof(rule)));
        rules.Add(rule);
        return this;
    }

    /// <summary>Strategy of the first rule matching the path, or null when no rule matches.</summary>
    public MergeStrategy? Match(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        return patterns.Count == 0 ? null : Lookup(PathPattern.Split(relativePath, nameof(relativePath)));
    }

    /// <summary>
    /// Runs <see cref="ContentMerger"/> for one path. Only call this for <see cref="MergeStrategy.ContentMerge"/>
    /// paths, and only where the base, ours and theirs blobs are available.
    /// </summary>
    public MergeOutput MergeContent(MergeInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var merger = ContentMerger ?? throw new InvalidOperationException("ContentMerge requires MergeRules.ContentMerger.");
        var output = merger(input);
        if (!Enum.IsDefined(output)) throw new InvalidOperationException("Unknown merge result.");
        return output;
    }

    internal MergeStrategy? Lookup(ReadOnlySpan<string> segments)
    {
        for (int i = 0; i < patterns.Count; i++)
            if (patterns[i].Matches(segments)) return rules[i].Strategy;
        return null;
    }
}

/// <summary>One path of a <see cref="MergePlan"/>. Missing entries mean the path is absent on that side.</summary>
public sealed record MergePlanEntry(string RelativePath, TreeEntry? Base, TreeEntry? Ours, TreeEntry? Theirs, MergeStrategy Strategy)
{
    /// <summary>Why the path is in conflict; set only for <see cref="MergeStrategy.Conflict"/>.</summary>
    public string? Detail { get; init; }

    /// <summary>True when base, ours and theirs all agree, so publishing or materialising the path is a no-op.</summary>
    public bool IsUnchanged => OriginalPath == null && Strategy == MergeStrategy.Ours && MergePlanner.Agrees(Ours, Base) && MergePlanner.Agrees(Theirs, Base);

    /// <summary>Pre-move path in the merge base when a logical identity was relocated.</summary>
    public string? OriginalPath { get; init; }

    /// <summary>Kind the merged tree should hold at this path; null when the path is in conflict or ends up absent.</summary>
    public EntryKind? ResultKind => Strategy switch
    {
        MergeStrategy.Ours => Ours?.Kind,
        MergeStrategy.Theirs => Theirs?.Kind,
        MergeStrategy.ContentMerge => EntryKind.File,
        MergeStrategy.Regenerate => (Ours ?? Theirs)?.Kind,
        _ => null,
    };
}

/// <summary>The classified three-way merge of one baseline with two sides. Immutable and free of file access.</summary>
public sealed class MergePlan
{
    private readonly Dictionary<string, MergePlanEntry> index;

    internal MergePlan(IReadOnlyList<MergePlanEntry> entries)
    {
        Entries = entries;
        index = new(entries.Count, MergePlanner.PathComparer);
        var changes = new List<MergePlanEntry>();
        int conflicts = 0, contentMerges = 0;
        foreach (var entry in entries)
        {
            index[entry.RelativePath] = entry;
            if (entry.Strategy == MergeStrategy.Conflict) conflicts++;
            if (entry.Strategy == MergeStrategy.ContentMerge) contentMerges++;
            if (!entry.IsUnchanged) changes.Add(entry);
        }
        Changes = changes.AsReadOnly();
        ConflictCount = conflicts;
        ContentMergeCount = contentMerges;
    }

    /// <summary>Every path of base, ours and theirs in ordinal order, so a parent always precedes its children.</summary>
    public IReadOnlyList<MergePlanEntry> Entries { get; }

    /// <summary>Entries that are not a plain no-op, in the same order as <see cref="Entries"/>.</summary>
    public IReadOnlyList<MergePlanEntry> Changes { get; }

    /// <summary>Number of entries whose strategy is <see cref="MergeStrategy.Conflict"/>.</summary>
    public int ConflictCount { get; }

    /// <summary>Paths selected for content callbacks in this plan. Count separately from actual invocation attempts.</summary>
    public int ContentMergeCount { get; }

    /// <summary>True when at least one path must be resolved by the caller.</summary>
    public bool HasConflicts => ConflictCount > 0;

    /// <summary>
    /// Finds the entry for a relative path. Both separators and one trailing separator are accepted, and the lookup
    /// ignores case on Windows. Returns null for paths outside the plan.
    /// </summary>
    public MergePlanEntry? GetEntry(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        if (index.TryGetValue(relativePath, out var entry)) return entry;
        string trimmed = relativePath.Length > 1 && relativePath[^1] is '/' or '\\' ? relativePath[..^1] : relativePath;
        var normalized = trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        return index.GetValueOrDefault(normalized);
    }
}

/// <summary>
/// Three-way planner over tree manifests. The path union is sorted, and working memory is proportional to
/// the plan itself, and nothing is read from or written to the file system. Content merging is delegated to
/// <see cref="MergeRules.ContentMerger"/> and regenerated paths are left to the caller, so a plan is a description of
/// the merged tree rather than an application of it.
/// </summary>
internal static class MergePlanner
{
    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static StringComparison PathComparison { get; } = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Classifies every path of base, ours and theirs. Both sides changed the same regular file into different
    /// content, one side deleted what the other changed, or the sides disagree on the entry kind: those are conflicts
    /// unless a rule decides them. A path whose merged ancestor is not a directory is forced into conflict as well, so
    /// applying the plan can never merge a file with the children of a directory.
    /// </summary>
    internal static MergePlan Plan(TreeManifest baseline, TreeManifest ours, TreeManifest theirs, MergeRules rules)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(theirs);
        ArgumentNullException.ThrowIfNull(rules);
        return PlanCore(Index(baseline), Index(ours), Index(theirs), rules);
    }

    internal static MergePlan PlanEntries(IEnumerable<Item> baseline, IEnumerable<Item> ours, IEnumerable<Item> theirs, MergeRules rules)
    {
        static Dictionary<string, TreeEntry> Map(IEnumerable<Item> items) => items
            .Where(i => i.Policy == EntryPolicy.Track).ToDictionary(i => i.Path, i => i.Entry, PathComparer);
        return PlanCore(Map(baseline), Map(ours), Map(theirs), rules);
    }

    private static MergePlan PlanCore(Dictionary<string, TreeEntry> baseEntries, Dictionary<string, TreeEntry> oursEntries,
        Dictionary<string, TreeEntry> theirsEntries, MergeRules rules)
    {
        var union = new SortedSet<string>(PathComparer);
        union.UnionWith(baseEntries.Keys);
        union.UnionWith(oursEntries.Keys);
        union.UnionWith(theirsEntries.Keys);
        string[] paths = [.. union];
        Array.Sort(paths, StringComparer.Ordinal); // ordinal order puts a parent before its children
        bool contentMergeAvailable = rules.ContentMerger is not null;
        var planned = new List<MergePlanEntry>(paths.Length);
        var kinds = new Dictionary<string, ResultKind>(paths.Length, PathComparer);
        foreach (string path in paths)
        {
            var guess = baseEntries.GetValueOrDefault(path);
            var mine = oursEntries.GetValueOrDefault(path);
            var other = theirsEntries.GetValueOrDefault(path);
            var rule = rules.Count == 0 ? null : rules.Lookup(PathPattern.Split(path, nameof(path)));
            var strategy = Decide(guess, mine, other, rule, contentMergeAvailable, out string? detail);
            if (rules.Decision(path) is { } decision)
            {
                strategy = decision.Action switch
                {
                    MergeSessionAction.Ours => MergeStrategy.Ours,
                    MergeSessionAction.Theirs => MergeStrategy.Theirs,
                    MergeSessionAction.Content => MergeStrategy.ContentMerge,
                    _ => throw new InvalidDataException("Unknown session decision.")
                };
                detail = null;
            }
            string? parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && kinds.TryGetValue(parent, out var ancestor) && ancestor != ResultKind.Directory &&
                strategy != MergeStrategy.Conflict && !Deletes(strategy, mine, other))
            {
                strategy = MergeStrategy.Conflict;
                detail = ancestor == ResultKind.Conflict
                    ? "Ancestor path is in conflict: " + parent
                    : "Ancestor path is not a directory in the merged result: " + parent;
            }
            kinds[path] = ResolveKind(strategy, mine, other);
            planned.Add(new MergePlanEntry(path, guess, mine, other, strategy) { Detail = detail });
        }
        return new MergePlan(planned.AsReadOnly());
    }

    /// <summary>True when both sides have the same entry, or both are absent.</summary>
    internal static bool Agrees(TreeEntry? left, TreeEntry? right) =>
        left is null ? right is null : right is not null && Equivalent(left, right);

    /// <summary>
    /// Compares two entries of one path. Directory content lives in separate child entries, and file identities are
    /// volume specific, so neither participates. Content hashes win over timestamps whenever both sides have one.
    /// </summary>
    internal static bool Equivalent(TreeEntry left, TreeEntry right)
    {
        if (left.Kind != right.Kind) return false;
        switch (left.Kind)
        {
            case EntryKind.Directory:
                return true;
            case EntryKind.FileLink or EntryKind.DirectoryLink or EntryKind.Junction:
                return left.InternalAbsolute == right.InternalAbsolute && string.Equals(left.LinkTarget, right.LinkTarget, PathComparison);
            default:
                if (left.Sha256 is { } leftHash && right.Sha256 is { } rightHash)
                    return left.Mode == right.Mode && string.Equals(leftHash, rightHash, StringComparison.OrdinalIgnoreCase);
                return left.Length == right.Length && left.LastWriteUtcTicks == right.LastWriteUtcTicks && left.Mode == right.Mode;
        }
    }

    private static MergeStrategy Decide(TreeEntry? baseline, TreeEntry? ours, TreeEntry? theirs, MergeStrategy? rule,
        bool contentMergeAvailable, out string? detail)
    {
        detail = null;
        switch (rule)
        {
            case MergeStrategy.Ours:
                return MergeStrategy.Ours;
            case MergeStrategy.Theirs:
                return MergeStrategy.Theirs;
            case MergeStrategy.Conflict:
                detail = "Rule marks the path as a conflict.";
                return MergeStrategy.Conflict;
        }

        bool oursChanged = !Agrees(ours, baseline);
        bool theirsChanged = !Agrees(theirs, baseline);
        if (!(oursChanged && theirsChanged)) return theirsChanged ? MergeStrategy.Theirs : MergeStrategy.Ours;
        if (Agrees(ours, theirs)) return MergeStrategy.Ours;

        if (ours is null || theirs is null)
        {
            // One side deleted what the other changed. Deletions carry no write time, so only a regenerate rule can
            // settle this without a decision from the caller.
            switch (rule)
            {
                case MergeStrategy.Regenerate:
                    return MergeStrategy.Regenerate;
                case MergeStrategy.LastWriterWins:
                    return ours is null ? MergeStrategy.Theirs : MergeStrategy.Ours;
                case MergeStrategy.ContentMerge:
                    detail = "Content merge does not resolve delete versus modify; the content merger would have no content on one side.";
                    return MergeStrategy.Conflict;
            }
            detail = ours is null ? "Ours deleted the path while theirs changed it." : "Theirs deleted the path while ours changed it.";
            return MergeStrategy.Conflict;
        }

        if (ours.Kind != theirs.Kind)
        {
            // No rule short of an explicit side wins turns a file into a directory or a link into a file; doing so
            // would silently drop one side's subtree.
            detail = $"Ours has {ours.Kind} but theirs has {theirs.Kind} at the same path.";
            return MergeStrategy.Conflict;
        }

        switch (rule)
        {
            case MergeStrategy.Regenerate:
                // A directory is never regenerated as a unit; its children are classified on their own.
                return ours.Kind == EntryKind.Directory ? MergeStrategy.Ours : MergeStrategy.Regenerate;
            case MergeStrategy.LastWriterWins:
                // Links carry no write time, so a tie falls back to ours; equal ticks also favour ours.
                return theirs.LastWriteUtcTicks > ours.LastWriteUtcTicks ? MergeStrategy.Theirs : MergeStrategy.Ours;
            case MergeStrategy.ContentMerge:
                if (ours.Kind != EntryKind.File || baseline is { Kind: not EntryKind.File })
                {
                    detail = "Only regular files can be content-merged.";
                    return MergeStrategy.Conflict;
                }
                if (!contentMergeAvailable)
                {
                    detail = "Rule asks for a content merge but the content merger (MergeRules.ContentMerger) is not set.";
                    return MergeStrategy.Conflict;
                }
                return MergeStrategy.ContentMerge;
        }

        detail = ours.Kind == EntryKind.File ? "Both sides changed the file content." : "Both sides changed the link target.";
        return MergeStrategy.Conflict;
    }

    private static ResultKind ResolveKind(MergeStrategy strategy, TreeEntry? ours, TreeEntry? theirs) => strategy switch
    {
        MergeStrategy.Ours => KindOf(ours),
        MergeStrategy.Theirs => KindOf(theirs),
        MergeStrategy.ContentMerge => ResultKind.NonDirectory,
        MergeStrategy.Regenerate => KindOf(ours ?? theirs),
        _ => ResultKind.Conflict,
    };

    private static ResultKind KindOf(TreeEntry? entry) =>
        entry is null ? ResultKind.Absent : entry.Kind == EntryKind.Directory ? ResultKind.Directory : ResultKind.NonDirectory;

    private static bool Deletes(MergeStrategy strategy, TreeEntry? ours, TreeEntry? theirs) => strategy switch
    {
        MergeStrategy.Ours => ours is null,
        MergeStrategy.Theirs => theirs is null,
        _ => false,
    };

    private static Dictionary<string, TreeEntry> Index(TreeManifest manifest)
    {
        var index = new Dictionary<string, TreeEntry>(manifest.Entries.Count, PathComparer);
        foreach (var entry in manifest.Entries) index.TryAdd(entry.RelativePath, entry);
        return index;
    }

    private enum ResultKind
    {
        Absent,
        Directory,
        NonDirectory,
        Conflict,
    }
}

/// <summary>A compiled path glob. Nothing here touches the file system.</summary>
internal sealed class PathPattern
{
    private static readonly char[] Separators = ['/', '\\'];
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly string[] segments;

    private PathPattern(string[] segments) => this.segments = segments;

    internal static PathPattern Parse(string pattern, string parameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(pattern);
        return new(Split(pattern, parameter));
    }

    /// <summary>Accepts both separators and rejects rooted paths, empty segments and '.'/'..' segments.</summary>
    internal static string[] Split(string path, string parameter)
    {
        if (string.IsNullOrEmpty(path)) throw new ArgumentException("Paths must not be empty.", parameter);
        if (Path.IsPathRooted(path) || path[0] is '/' or '\\')
            throw new ArgumentException("Paths must be relative: " + path, parameter);
        // One trailing separator only says "this is a directory"; every other empty segment is an error.
        var trimmed = path.Length > 1 && path[^1] is '/' or '\\' ? path[..^1] : path;
        var segments = trimmed.Split(Separators);
        foreach (var segment in segments)
            if (segment.Length == 0 || segment is "." or "..")
                throw new ArgumentException("Invalid path segment '" + segment + "' in: " + path, parameter);
        return segments;
    }

    /// <summary>True when the pattern matches the path itself or one of its ancestors, so a directory covers its subtree.</summary>
    internal bool Matches(ReadOnlySpan<string> path)
    {
        int count = segments.Length;
        int stride = count + 1;
        Span<bool> buffer = stride <= 128 ? stackalloc bool[2 * stride] : new bool[2 * stride];
        var current = buffer[..stride];
        var next = buffer[stride..];
        current.Clear();
        current[0] = true;
        SkipAnyDepth(current);
        for (int i = 0; i < path.Length; i++)
        {
            if (i > 0 && current[count]) return true; // a proper ancestor matched
            next.Clear();
            for (int pos = 0; pos < count; pos++)
            {
                if (!current[pos]) continue;
                if (segments[pos] == "**") next[pos] = true; // '**' swallows the segment and stays reachable
                else if (MatchSegment(segments[pos], path[i])) next[pos + 1] = true;
            }
            SkipAnyDepth(next);
            var swap = current;
            current = next;
            next = swap;
        }
        return current[count];

        // '**' also matches zero segments, so reachability skips past it.
        void SkipAnyDepth(Span<bool> states)
        {
            for (int pos = 0; pos < count; pos++)
                if (states[pos] && segments[pos] == "**") states[pos + 1] = true;
        }
    }

    /// <summary>Greedy single-segment matcher: '?' takes one character, '*' a run; it backtracks only to the last '*'.</summary>
    private static bool MatchSegment(string pattern, string segment)
    {
        if (pattern.AsSpan().IndexOfAny('*', '?') < 0) return string.Equals(pattern, segment, Comparison);
        ReadOnlySpan<char> p = pattern;
        ReadOnlySpan<char> s = segment;
        int pi = 0, si = 0, star = -1, mark = 0;
        while (si < s.Length)
        {
            if (pi < p.Length && p[pi] == '?') { pi++; si++; }
            else if (pi < p.Length && p[pi] == '*') { star = pi++; mark = si; }
            else if (pi < p.Length && Same(p[pi], s[si])) { pi++; si++; }
            else if (star >= 0) { pi = star + 1; si = ++mark; }
            else return false;
        }
        while (pi < p.Length && p[pi] == '*') pi++;
        return pi == p.Length;
    }

    private static bool Same(char left, char right) =>
        left == right || Comparison == StringComparison.OrdinalIgnoreCase && char.ToUpperInvariant(left) == char.ToUpperInvariant(right);
}
