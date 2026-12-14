using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>Concurrent publication on one branch (CAS exclusivity) alternating with one branch per worker.</summary>
internal static class PublishChecks
{
    public static void Run(string parent, Options options, Report report)
    {
        const string command = "publish";
        options.Allow("files", "rounds", "workers", "keep");
        int files = options.Positive("files", 8, 2000);
        int rounds = options.Positive("rounds", 2, 50);
        int workers = options.Positive("workers", 4, 64);
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.Seed(source, files);
        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var initial = store.Initialize("main", source);
            report.Check(command, "initialize", initial.ToString().Length > 0, initial.ToString());
            for (int round = 0; round < rounds; round++) Round(store, sandbox, report, command, round, workers, files);
            var head = store.Head("main");
            report.Check(command, "head-valid", head.ToString().Length > 0, head.ToString());
            report.Check(command, "manifest", store.Manifest(head) != null, head.ToString());
            store.CollectGarbage();
            var afterGc = store.Head("main");
            report.Check(command, "gc-head", afterGc == head, afterGc.ToString());
            report.Check(command, "gc-manifest", store.Manifest(afterGc) != null);
            string gcContent = Verify.Generation(store, afterGc, files, _ => 0);
            report.Check(command, "gc-content", gcContent.Length == 0, gcContent);
        }
        finally
        {
            string release = StoreRelease.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }

    private static void Round(SnapshotStore store, Sandbox sandbox, Report report, string command, int round, int workers, int files)
    {
        string label = "r" + round.ToString(CultureInfo.InvariantCulture);
        bool shared = round % 2 == 0;
        var head = store.Head("main");
        // A later round inherits earlier winners' files. Give each round a distinct marker namespace.
        string markerRoot = Path.Combine("markers", label);
        string Marker(int worker) => Path.Combine(markerRoot, $"w{worker}.txt");
        var workspaces = new Workspace?[workers];
        var targets = new string[workers];
        var extra = new int[workers];
        var markers = new string[workers];
        var prepareErrors = new string?[workers];
        var prepareMs = new double[workers];

        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
        {
            targets[i] = shared ? "main" : "p" + round.ToString(CultureInfo.InvariantCulture) + "-" + i.ToString(CultureInfo.InvariantCulture);
            try
            {
                if (!shared) store.CreateBranch(targets[i], head);
                var (forkMs, workspace) = Timed.Measure(() => store.Fork("main",
                    sandbox.PathOf("publish-" + label + "-w" + i.ToString(CultureInfo.InvariantCulture))));
                workspaces[i] = workspace;
                prepareMs[i] = forkMs;
                extra[i] = files + i;
                markers[i] = "worker=" + i.ToString(CultureInfo.InvariantCulture) + ";round=" + round.ToString(CultureInfo.InvariantCulture) +
                    ";target=" + targets[i];
                Data.Write(workspace.Root, extra[i], round + 1);
                Directory.CreateDirectory(Path.Combine(workspace.Root, markerRoot));
                File.WriteAllText(Path.Combine(workspace.Root, Marker(i)), markers[i]);
                workspace.Checkpoint();
            }
            catch (Exception exception)
            {
                prepareErrors[i] = exception.GetType().Name + ": " + exception.Message;
            }
        });

        string? prepareFailure = Errors.First(prepareErrors);
        report.Check(command, label + "-prepare", prepareFailure == null, prepareFailure ?? "");
        for (int i = 0; i < workers; i++)
            if (prepareErrors[i] == null)
                report.Time(command, "fork", label + "-w" + i.ToString(CultureInfo.InvariantCulture), prepareMs[i]);
        int attempted = prepareErrors.Count(error => error == null);

        var published = new bool[workers];
        var publishHeads = new GenerationId[workers];
        var publishErrors = new string?[workers];
        var publishMs = new double[workers];
        Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
        {
            var workspace = workspaces[i];
            if (prepareErrors[i] != null || workspace == null) return;
            try
            {
                var (elapsed, result) = Timed.Measure(() => store.Publish(workspace, targets[i], head));
                publishMs[i] = elapsed;
                published[i] = result.Published;
                publishHeads[i] = result.Head;
            }
            catch (Exception exception)
            {
                publishErrors[i] = exception.GetType().Name + ": " + exception.Message;
            }
        });

        int successes = published.Count(value => value);
        int exceptions = publishErrors.Count(error => error != null);
        string summary = "workers=" + workers.ToString(CultureInfo.InvariantCulture) +
            ";attempted=" + attempted.ToString(CultureInfo.InvariantCulture) +
            ";published=" + successes.ToString(CultureInfo.InvariantCulture) +
            ";exceptions=" + exceptions.ToString(CultureInfo.InvariantCulture);
        if (shared)
        {
            // Publish reports a stale expectation with Published=false and the observed head, not an exception.
            report.Check(command, label + "-exclusive", attempted == workers && successes == 1 && exceptions == 0, summary);
            int winner = Array.IndexOf(published, true);
            if (winner >= 0)
            {
                var storeHead = store.Head("main");
                report.Check(command, label + "-head", storeHead == publishHeads[winner] && storeHead != head,
                    "head=" + storeHead + "; result=" + publishHeads[winner] + "; previous=" + head);
                report.Check(command, label + "-observed-heads", publishHeads.All(id => id == storeHead),
                    "observed=" + string.Join(',', publishHeads));
                bool hasMarker = Verify.Read(store, storeHead, Marker(winner), out string markerText);
                report.Check(command, label + "-winner-marker", hasMarker && markerText == markers[winner], markerText);
                bool hasFile = Verify.Read(store, storeHead, Data.Relative(extra[winner]), out string fileText);
                report.Check(command, label + "-winner-file", hasFile && fileText == Data.Content(extra[winner], round + 1),
                    fileText);
                string baseErrors = Verify.Generation(store, storeHead, files, _ => 0);
                report.Check(command, label + "-base-content", baseErrors.Length == 0, baseErrors);
                var losers = new List<string>();
                for (int i = 0; i < workers; i++)
                {
                    if (i == winner) continue;
                    if (Verify.Read(store, storeHead, Marker(i), out _))
                        losers.Add(i.ToString(CultureInfo.InvariantCulture));
                }
                report.Check(command, label + "-loser-markers", losers.Count == 0,
                    losers.Count == 0 ? "absent" : "present:" + string.Join(',', losers));
            }
            else
            {
                report.Check(command, label + "-winner", false, "no publication reported Published; " + summary);
            }
        }
        else
        {
            report.Check(command, label + "-parallel", successes == attempted && exceptions == 0, summary);
            var headDetail = new List<string>();
            for (int i = 0; i < workers; i++)
            {
                if (prepareErrors[i] != null) continue;
                var branchHead = store.Head(targets[i]);
                if (branchHead != publishHeads[i]) headDetail.Add(targets[i] + "=" + branchHead + "!=" + publishHeads[i]);
                bool markerOk = Verify.Read(store, branchHead,
                    Marker(i), out string markerText) &&
                    markerText == markers[i];
                report.Check(command, label + "-marker-" + i.ToString(CultureInfo.InvariantCulture), markerOk, markerOk ? "" : markerText);
            }
            report.Check(command, label + "-branch-heads", headDetail.Count == 0, string.Join(';', headDetail));
            var mainHead = store.Head("main");
            report.Check(command, label + "-main-unchanged", mainHead == head, "main=" + mainHead + "; expected=" + head);
        }

        for (int i = 0; i < workers; i++)
            if (prepareErrors[i] == null)
                report.Time(command, "publish", label + "-w" + i.ToString(CultureInfo.InvariantCulture), publishMs[i],
                    published[i] ? 1 : 0, publishErrors[i] ?? "");

        var cleanupErrors = new List<string>();
        foreach (var workspace in workspaces)
        {
            if (workspace == null) continue;
            string cleanup = Workspaces.Close(workspace, true);
            if (cleanup.Length > 0) cleanupErrors.Add(cleanup);
        }
        report.Check(command, label + "-cleanup", cleanupErrors.Count == 0, string.Join(';', cleanupErrors));
    }
}
