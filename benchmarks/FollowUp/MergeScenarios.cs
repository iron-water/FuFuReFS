using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.FollowUp;

/// <summary>Plans a three-way merge and records ContentMerge and Conflict entries without publishing the conflict.</summary>
internal static class MergeScenarios
{
    private const int ExpectedContentMerges = 2;
    private const int ExpectedConflicts = 2;

    public static void Run(string parent, Options options, Report report)
    {
        const string command = "merge";
        options.Allow("keep");
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.SeedMerge(source);
        report.Info(command, "build", SupportInfo.Build());
        report.Info(command, "volume", SupportInfo.Volume(ReFS.Probe(sandbox.Root)));

        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var baseline = store.Initialize("merge/main", source);
            report.Check(command, "initialize", baseline.ToString().Length > 0, baseline.ToString());
            string seedVerify = Verify.Sample(store, baseline, source, Data.MergeSeedFiles.Length,
                store.Manifest(baseline));
            report.Check(command, "seed", seedVerify.Length == 0, seedVerify);
            var ours = store.Fork("merge/main", sandbox.PathOf("ours"));
            var theirs = store.Fork("merge/main", sandbox.PathOf("theirs"));
            try
            {
                ApplyOurs(ours.Root);
                ApplyTheirs(theirs.Root);
                var (oursMs, oursCheckpoint) = Timed.Measure(() => ours.Checkpoint());
                var (theirsMs, theirsCheckpoint) = Timed.Measure(() => theirs.Checkpoint());
                report.Info(command, "ours-checkpoint", "ms=" + oursMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
                    ";changed=" + oursCheckpoint.ChangedPaths +
                    ";incremental=" + oursCheckpoint.Incremental +
                    ";journalRecords=" + oursCheckpoint.JournalRecords);
                report.Info(command, "theirs-checkpoint", "ms=" + theirsMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
                    ";changed=" + theirsCheckpoint.ChangedPaths +
                    ";incremental=" + theirsCheckpoint.Incremental +
                    ";journalRecords=" + theirsCheckpoint.JournalRecords);

                var (publishMs, published) = Timed.Measure(() => store.Publish(theirs, "merge/main", baseline));
                report.Measure(command, "publish", "theirs", publishMs, published.Published, null, "head=" + published.Head);
                if (!published.Published) return;

                var rules = new MergeRules().Add("auto/**", MergeStrategy.ContentMerge);
#if STREAM_MERGE
                rules.ContentMerger = input =>
                {
                    input.Base?.CopyTo(input.Output);
                    input.Output.WriteByte((byte)'|');
                    input.Ours.CopyTo(input.Output);
                    input.Output.WriteByte((byte)'|');
                    input.Theirs.CopyTo(input.Output);
                    return MergeOutput.Written;
                };
#else
                rules.ContentMerger = input => new MergeOutput(Encoding.UTF8.GetBytes(Compose(input)));
#endif

                var (planMs, plan) = Timed.Measure(() =>
                    store.PlanMerge(baseline, oursCheckpoint.Id, theirsCheckpoint.Id, rules));
                int contentMerges = plan.Entries.Count(entry => entry.Strategy == MergeStrategy.ContentMerge);
                int conflicts = plan.Entries.Count(entry => entry.Strategy == MergeStrategy.Conflict);
                string verification = VerifyPlan(store, plan, rules, baseline, oursCheckpoint.Id, theirsCheckpoint.Id,
                    out string mergedDigest);
                bool planOk = verification.Length == 0 && contentMerges == ExpectedContentMerges &&
                    conflicts == ExpectedConflicts && plan.ConflictCount == conflicts;
                report.Measure(command, "merge-plan", "plan", planMs, planOk, plan.Entries.Count,
                    "contentMerge=" + contentMerges +
                    ";conflict=" + conflicts +
                    ";conflictCount=" + plan.ConflictCount +
                    ";changes=" + plan.Changes.Count +
                    ";entries=" + plan.Entries.Count +
                    ";hasConflicts=" + plan.HasConflicts +
                    ";mergedSha256=" + mergedDigest +
                    ";verify=" + (verification.Length == 0 ? "ok" : verification));
                report.Count(command, "contentmerge-count", contentMerges == ExpectedContentMerges, contentMerges,
                    "expected=" + ExpectedContentMerges + ";rule=auto/**");
                report.Count(command, "conflict-count", conflicts == ExpectedConflicts, conflicts,
                    "expected=" + ExpectedConflicts + ";paths=" + string.Join(',', Data.ConflictPaths));

                // Now ours is based on the old head; publishing with merge rules exercises the same plan after a
                // concurrent publication. Conflicts make the publish fail without applying anything.
                var (publishPlanMs, result) = Timed.Measure(() =>
                    store.Publish(ours, "merge/main", published.Head, rules));
                int publishedContentMerges = result.Plan?.Entries.Count(entry => entry.Strategy == MergeStrategy.ContentMerge) ?? -1;
                int publishedConflicts = result.Plan?.Entries.Count(entry => entry.Strategy == MergeStrategy.Conflict) ?? -1;
                bool publishPlanOk = !result.Published && result.Plan != null &&
                    publishedContentMerges == contentMerges && publishedConflicts == conflicts;
                report.Measure(command, "merge-publish", "plan", publishPlanMs, publishPlanOk,
                    result.Plan?.Entries.Count ?? 0,
                    "published=" + result.Published +
                    ";contentMerge=" + publishedContentMerges +
                    ";conflict=" + publishedConflicts +
                    ";head=" + result.Head);
            }
            finally
            {
                string oursCleanup = Workspaces.Close(ours);
                if (oursCleanup.Length > 0) report.Check(command, "ours-cleanup", false, oursCleanup);
                string theirsCleanup = Workspaces.Close(theirs);
                if (theirsCleanup.Length > 0) report.Check(command, "theirs-cleanup", false, theirsCleanup);
            }
        }
        finally
        {
            string release = Workspaces.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }

    private static void ApplyOurs(string root)
    {
        Data.WriteText(root, Data.ContentMergePaths[0], "ours-auto-a");
        Data.WriteText(root, Data.ContentMergePaths[1], "ours-auto-b");
        Data.WriteText(root, Data.ConflictPaths[0], "ours-conflict-modify");
        Data.Delete(root, Data.ConflictPaths[1]);
        Data.WriteText(root, Path.Combine("same", "same.txt"), "same-new");
        Data.WriteText(root, "ours-only.txt", "ours-only-changed");
    }

    private static void ApplyTheirs(string root)
    {
        Data.WriteText(root, Data.ContentMergePaths[0], "theirs-auto-a");
        Data.WriteText(root, Data.ContentMergePaths[1], "theirs-auto-b");
        Data.WriteText(root, Data.ConflictPaths[0], "theirs-conflict-modify");
        Data.WriteText(root, Data.ConflictPaths[1], "theirs-conflict-delete");
        Data.WriteText(root, Path.Combine("same", "same.txt"), "same-new");
        Data.WriteText(root, "theirs-only.txt", "theirs-only-changed");
    }

    private static string VerifyPlan(SnapshotStore store, MergePlan plan, MergeRules rules, GenerationId baseline,
        GenerationId ours, GenerationId theirs, out string mergedDigest)
    {
        var failures = new List<string>();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in Data.ContentMergePaths)
        {
            var entry = plan.GetEntry(path);
            if (entry is null || entry.Strategy != MergeStrategy.ContentMerge)
            {
                failures.Add(path + "=strategy:" + (entry?.Strategy.ToString() ?? "missing"));
                continue;
            }
            if (entry.Detail != null) failures.Add(path + "=unexpected-detail");
#if STREAM_MERGE
            using var a = store.OpenRead(baseline, path);
            using var b = store.OpenRead(ours, path);
            using var c = store.OpenRead(theirs, path);
            using var output = new MemoryStream();
            var result = rules.MergeContent(new(path, a, b, c, output));
            var expected = Read(store, baseline, path).Concat("|"u8.ToArray()).Concat(Read(store, ours, path))
                .Concat("|"u8.ToArray()).Concat(Read(store, theirs, path));
            if (result != MergeOutput.Written || !output.ToArray().SequenceEqual(expected)) failures.Add(path + "=content");
            digest.AppendData(output.ToArray());
#else
            var input = new MergeInput(path,
                Read(store, baseline, path),
                Read(store, ours, path),
                Read(store, theirs, path));
            var output = rules.MergeContent(input);
            byte[] expected = Encoding.UTF8.GetBytes(Compose(input));
            if (output.Content is null || !output.Content.AsSpan().SequenceEqual(expected))
            {
                failures.Add(path + "=content");
                continue;
            }
            digest.AppendData(output.Content);
#endif
        }
        foreach (string path in Data.ConflictPaths)
        {
            var entry = plan.GetEntry(path);
            if (entry is null || entry.Strategy != MergeStrategy.Conflict)
                failures.Add(path + "=strategy:" + (entry?.Strategy.ToString() ?? "missing"));
            else if (string.IsNullOrEmpty(entry.Detail))
                failures.Add(path + "=missing-detail");
        }
        mergedDigest = Convert.ToHexString(digest.GetHashAndReset());
        return string.Join(';', failures);
    }

    private static byte[] Read(SnapshotStore store, GenerationId id, string relative)
    {
        using var stream = store.OpenRead(id, relative);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

#if !STREAM_MERGE
    private static string Compose(MergeInput input) =>
        Decode(input.Base) + "|" + Decode(input.Ours) + "|" + Decode(input.Theirs);

    private static string Decode(byte[]? content) => content is null ? "" : Encoding.UTF8.GetString(content);
#endif
}
