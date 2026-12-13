using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>Creation curve: fork, destroy and branch pointer creation at each requested parallelism.</summary>
internal static class CreateChecks
{
    public static void Run(string parent, Options options, Report report)
    {
        const string command = "create";
        options.Allow("files", "levels", "per-level", "keep");
        int files = options.Positive("files", 4, 2000);
        int perLevel = options.Positive("per-level", 4, 128);
        int[] levels = options.IntList("levels", 1, 2, 4);
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.Seed(source, files);
        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var head = store.Initialize("main", source);
            report.Check(command, "initialize", head.ToString().Length > 0, head.ToString());
            foreach (int level in levels)
            {
                string label = "p" + level.ToString(CultureInfo.InvariantCulture);
                var workspaces = new Workspace?[perLevel];
                var forkMs = new double[perLevel];
                var forkErrors = new string?[perLevel];
                double forkWall = Timed.Ms(() => Parallel.For(0, perLevel, new ParallelOptions { MaxDegreeOfParallelism = level }, i =>
                {
                    try
                    {
                        var (elapsed, workspace) = Timed.Measure(() => store.Fork("main",
                            sandbox.PathOf("curve-" + label + "-w" + i.ToString(CultureInfo.InvariantCulture))));
                        forkMs[i] = elapsed;
                        workspaces[i] = workspace;
                    }
                    catch (Exception exception)
                    {
                        forkErrors[i] = exception.GetType().Name + ": " + exception.Message;
                    }
                }));
                report.Time(command, "fork", label + "-wall", forkWall, perLevel, "parallelism=" + level.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < perLevel; i++)
                {
                    if (workspaces[i] == null && forkErrors[i] == null) continue;
                    report.Time(command, "fork", label + "-w" + i.ToString(CultureInfo.InvariantCulture), forkMs[i], null,
                        forkErrors[i] ?? "");
                }
                string? forkFailure = Errors.First(forkErrors);
                report.Check(command, label + "-fork", forkFailure == null, forkFailure ?? "");
                var wrongBase = workspaces.OfType<Workspace>().Where(workspace => workspace.Base != head)
                    .Select(workspace => workspace.Base.ToString()).ToArray();
                report.Check(command, label + "-base", wrongBase.Length == 0, string.Join(';', wrongBase));

                var destroyMs = new double[perLevel];
                var destroyErrors = new string?[perLevel];
                double destroyWall = Timed.Ms(() => Parallel.For(0, perLevel, new ParallelOptions { MaxDegreeOfParallelism = level }, i =>
                {
                    var workspace = workspaces[i];
                    if (workspace == null) return;
                    string error = "";
                    destroyMs[i] = Timed.Ms(() => error = Workspaces.Close(workspace, true));
                    if (error.Length > 0) destroyErrors[i] = error;
                }));
                report.Time(command, "destroy", label + "-wall", destroyWall, perLevel, "parallelism=" + level.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < perLevel; i++)
                    if (workspaces[i] != null)
                        report.Time(command, "destroy", label + "-w" + i.ToString(CultureInfo.InvariantCulture), destroyMs[i], null,
                            destroyErrors[i] ?? "");
                string? destroyFailure = Errors.First(destroyErrors);
                report.Check(command, label + "-destroy", destroyFailure == null, destroyFailure ?? "");
                int leftovers = workspaces.OfType<Workspace>().Count(workspace => Directory.Exists(workspace.Root));
                report.Check(command, label + "-destroyed", leftovers == 0, "remaining=" + leftovers.ToString(CultureInfo.InvariantCulture));

                for (int i = 0; i < perLevel; i++)
                {
                    string branch = "curve-" + label + "-" + i.ToString(CultureInfo.InvariantCulture);
                    double branchMs = Timed.Ms(() => store.CreateBranch(branch, head));
                    report.Time(command, "branch", label + "-" + i.ToString(CultureInfo.InvariantCulture), branchMs);
                    report.Check(command, label + "-branch-" + i.ToString(CultureInfo.InvariantCulture),
                        store.Head(branch) == head, store.Head(branch).ToString());
                }
                report.Check(command, label + "-main", store.Head("main") == head, store.Head("main").ToString());
            }
            report.Check(command, "manifest", store.Manifest(head) != null);
            string content = Verify.Generation(store, head, files, _ => 0);
            report.Check(command, "content", content.Length == 0, content);
            store.CollectGarbage();
            report.Check(command, "gc-head", store.Head("main") == head, store.Head("main").ToString());
            string gcContent = Verify.Generation(store, head, files, _ => 0);
            report.Check(command, "gc-content", gcContent.Length == 0, gcContent);
        }
        finally
        {
            string release = StoreRelease.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }
}
