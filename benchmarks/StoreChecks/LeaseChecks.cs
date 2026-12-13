using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>A live workspace lease must keep its base generation usable while GC runs against active churn.</summary>
internal static class LeaseChecks
{
    public static void Run(string parent, Options options, Report report)
    {
        const string command = "lease";
        options.Allow("files", "workers", "cycles", "keep");
        int files = options.Positive("files", 8, 1000);
        int workers = options.Positive("workers", 2, 32);
        int cycles = options.Positive("cycles", 2, 50);
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.Seed(source, files);
        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var initial = store.Initialize("main", source);
            report.Check(command, "initialize", initial.ToString().Length > 0, initial.ToString());

            var guard = store.Fork("main", sandbox.PathOf("guard"));
            Data.Write(guard.Root, files, 1);
            var guardCheckpoint = guard.Checkpoint();
            report.Check(command, "guard-checkpoint", guardCheckpoint.Id != initial, guardCheckpoint.Id.ToString());

            using var stop = new CancellationTokenSource();
            var gcErrors = new List<string>();
            int gcRuns = 0;
            var gcTask = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        store.CollectGarbage();
                        Interlocked.Increment(ref gcRuns);
                    }
                    catch (Exception exception)
                    {
                        lock (gcErrors) gcErrors.Add(exception.GetType().Name + ": " + exception.Message);
                        return;
                    }
                    Thread.Sleep(5);
                }
            });

            int jobs = workers * cycles;
            var churnErrors = new string?[jobs];
            var churnPublished = new bool[jobs];
            Parallel.For(0, jobs, new ParallelOptions { MaxDegreeOfParallelism = workers }, n =>
            {
                var workspace = default(Workspace);
                try
                {
                    int cycle = n / workers;
                    workspace = store.Fork("main", sandbox.PathOf("churn-" + n.ToString(CultureInfo.InvariantCulture)));
                    Data.Write(workspace.Root, files + 1 + n, cycle + 1);
                    workspace.Checkpoint();
                    var head = store.Head("main");
                    var result = store.Publish(workspace, "main", head);
                    churnPublished[n] = result.Published;
                }
                catch (Exception exception)
                {
                    churnErrors[n] = exception.GetType().Name + ": " + exception.Message;
                }
                finally
                {
                    if (workspace != null)
                    {
                        string cleanup = Workspaces.Close(workspace, true);
                        if (cleanup.Length > 0) churnErrors[n] = (churnErrors[n] ?? "") + cleanup;
                    }
                }
            });
            int published = churnPublished.Count(value => value);
            report.Info(command, "churn",
                "published=" + published.ToString(CultureInfo.InvariantCulture) + " of " + jobs.ToString(CultureInfo.InvariantCulture));
            string? churnFailure = Errors.First(churnErrors);
            report.Check(command, "churn-errors", churnFailure == null, churnFailure ?? "");

            string guardBase = Verify.RootTree(guard.Root, files, _ => 0);
            bool guardAdded = Data.TryRead(guard.Root, files, out int guardVersion) && guardVersion == 1;
            report.Check(command, "guard-live", guardBase.Length == 0 && guardAdded, guardBase + ";" +
                (Data.TryRead(guard.Root, files, out int current) ? current.ToString(CultureInfo.InvariantCulture) : "missing"));

            var baseProtect = guard.Restore(guard.Base);
            report.Check(command, "guard-restore-protect", baseProtect.Id.ToString().Length > 0, baseProtect.Id.ToString());
            string baseErrors = Verify.RootTree(guard.Root, files, _ => 0);
            report.Check(command, "guard-restore-base", baseErrors.Length == 0, baseErrors);
            report.Check(command, "guard-restore-removes-added", !File.Exists(Path.Combine(guard.Root, Data.Relative(files))));
            var checkpointProtect = guard.Restore(guardCheckpoint.Id);
            report.Check(command, "guard-checkpoint-protect", checkpointProtect.Id.ToString().Length > 0, checkpointProtect.Id.ToString());
            bool checkpointRestored = Data.TryRead(guard.Root, files, out int restored) && restored == 1;
            report.Check(command, "guard-restore-checkpoint", checkpointRestored,
                Data.TryRead(guard.Root, files, out int check) ? check.ToString(CultureInfo.InvariantCulture) : "missing");

            stop.Cancel();
            gcTask.GetAwaiter().GetResult();
            report.Check(command, "gc-errors", gcErrors.Count == 0, string.Join(';', gcErrors));
            report.Info(command, "gc-runs", gcRuns.ToString(CultureInfo.InvariantCulture));

            string guardCleanup = Workspaces.Close(guard, true);
            report.Check(command, "guard-cleanup", guardCleanup.Length == 0, guardCleanup);
            store.CollectGarbage();
            var head = store.Head("main");
            report.Check(command, "head-valid", head.ToString().Length > 0, head.ToString());
            report.Check(command, "head-manifest", store.Manifest(head) != null);
            string headErrors = Verify.Generation(store, head, files, _ => 0);
            report.Check(command, "head-content", headErrors.Length == 0, headErrors);

            bool oldRetained;
            try
            {
                store.Manifest(initial);
                oldRetained = true;
            }
            catch (Exception)
            {
                oldRetained = false;
            }
            report.Info(command, "old-generation", oldRetained ? "retained after final GC" : "collected by final GC");

            var probe = store.Fork("main", sandbox.PathOf("probe"));
            try
            {
                Data.Write(probe.Root, files + 999, 5);
                probe.Checkpoint();
                var expected = store.Head("main");
                var result = store.Publish(probe, "main", expected);
                report.Check(command, "write-after-gc", result.Published, "head=" + result.Head);
            }
            finally
            {
                string probeCleanup = Workspaces.Close(probe, true);
                if (probeCleanup.Length > 0) report.Check(command, "probe-cleanup", false, probeCleanup);
            }
        }
        finally
        {
            string release = StoreRelease.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }
}
