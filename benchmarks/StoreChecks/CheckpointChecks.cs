using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>Delta checkpoint curve: each step changes a fixed number of files and checkpoints once.</summary>
internal static class CheckpointChecks
{
    public static void Run(string parent, Options options, Report report)
    {
        const string command = "checkpoint";
        options.Allow("files", "steps", "delta", "keep");
        int files = options.Positive("files", 100, 10000);
        int steps = options.Positive("steps", 10, 200);
        int delta = options.Positive("delta", 10, 5000);
        long touched = (long)steps * delta;
        if (touched > files)
            throw new ArgumentException("--files must be at least steps*delta = " + touched.ToString(CultureInfo.InvariantCulture));
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.Seed(source, files);
        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var initial = store.Initialize("main", source);
            report.Check(command, "initialize", initial.ToString().Length > 0, initial.ToString());
            var workspace = store.Fork("main", sandbox.PathOf("ws"));
            try
            {
                int FinalVersion(int index) => index < touched ? index / delta + 1 : 0;
                var previous = initial;
                var checkpoints = new List<GenerationId>();
                double total = 0;
                for (int step = 1; step <= steps; step++)
                {
                    for (int j = 0; j < delta; j++)
                    {
                        int index = (step - 1) * delta + j;
                        Data.Write(workspace.Root, index, step);
                    }
                    var (elapsed, checkpoint) = Timed.Measure(() => workspace.Checkpoint());
                    total += elapsed;
                    checkpoints.Add(checkpoint.Id);
                    string name = "step" + step.ToString(CultureInfo.InvariantCulture);
                    report.Time(command, "checkpoint", name, elapsed, checkpoint.ChangedPaths,
                        "incremental=" + checkpoint.Incremental.ToString(CultureInfo.InvariantCulture) +
                        "; journal=" + checkpoint.JournalRecords.ToString(CultureInfo.InvariantCulture) +
                        "; fallback=" + (checkpoint.FallbackReason ?? "-"));
                    report.Check(command, name + "-new", checkpoint.Id != previous, checkpoint.Id.ToString());
                    report.Check(command, name + "-changed", checkpoint.ChangedPaths == delta,
                        "changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                        "; expected=" + delta.ToString(CultureInfo.InvariantCulture));
                    int diffs;
                    try
                    {
                        diffs = workspace.Diff(previous, checkpoint.Id).Count;
                    }
                    catch (Exception exception)
                    {
                        diffs = -1;
                        report.Info(command, "diff-error", exception.GetType().Name + ": " + exception.Message);
                    }
                    report.Check(command, name + "-diff", diffs == delta,
                        "diff=" + diffs.ToString(CultureInfo.InvariantCulture) + "; expected=" + delta.ToString(CultureInfo.InvariantCulture));
                    previous = checkpoint.Id;
                }
                report.Time(command, "checkpoint", "total", total, steps, "delta=" + delta.ToString(CultureInfo.InvariantCulture));

                var first = checkpoints[0];
                var protectingFirst = workspace.Restore(first);
                report.Check(command, "restore-first-protect", protectingFirst.Id.ToString().Length > 0, protectingFirst.Id.ToString());
                string firstErrors = Verify.RootTree(workspace.Root, files, index => index < delta ? 1 : 0);
                report.Check(command, "restore-first-content", firstErrors.Length == 0, firstErrors);
                var protectingFinal = workspace.Restore(previous);
                report.Check(command, "restore-final-protect", protectingFinal.Id.ToString().Length > 0, protectingFinal.Id.ToString());
                string finalErrors = Verify.RootTree(workspace.Root, files, FinalVersion);
                report.Check(command, "restore-final-content", finalErrors.Length == 0, finalErrors);

                var headBefore = store.Head("main");
                var (publishMs, result) = Timed.Measure(() => store.Publish(workspace, "main", headBefore));
                report.Time(command, "publish", "final", publishMs, files);
                report.Check(command, "publish", result.Published, "head=" + result.Head);
                var head = store.Head("main");
                report.Check(command, "head-advanced", result.Published && head == result.Head && head != headBefore, "head=" + head);
                string headErrors = Verify.Generation(store, head, files, FinalVersion);
                report.Check(command, "head-content", headErrors.Length == 0, headErrors);

                store.CollectGarbage();
                report.Check(command, "gc-head", store.Head("main") == head, store.Head("main").ToString());
                string gcErrors = Verify.Generation(store, head, files, FinalVersion);
                report.Check(command, "gc-content", gcErrors.Length == 0, gcErrors);
            }
            finally
            {
                string cleanup = Workspaces.Close(workspace, true);
                if (cleanup.Length > 0) report.Check(command, "workspace-cleanup", false, cleanup);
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
