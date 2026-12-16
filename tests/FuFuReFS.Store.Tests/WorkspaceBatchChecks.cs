using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Targeted checks for the batch engine: fixed source generation, shared plan, batched forks, checkpoints and
/// releases, adaptive widths, strict arguments and leases that survive failures and cancellation.
/// The caller supplies a temporary directory; every case creates its own store below it.
/// </summary>
internal static class WorkspaceBatchChecks
{
    internal static void Run(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A temporary root is required.", nameof(root));
        string run = Path.Combine(Path.GetFullPath(root), "workspace-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        try
        {
            Parameters(Case(run, "parameters"));
            Branches(Case(run, "branches"));
            Anchor(Case(run, "anchor"));
            Workflow(Case(run, "workflow"));
            Failure(Case(run, "failure"));
            Cancellation(Case(run, "cancellation"));
            Exclusive(Case(run, "exclusive"));
            Abandon(Case(run, "abandon"));
            Adaptive(Case(run, "adaptive"));
            Check(true, "all workspace batch checks");
        }
        finally
        {
            try { ReFS.DeleteDirectory(run); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // Strict arguments: nothing is created before every option, the plan, the directory and every branch name pass.
    private static void Parameters(string caseDir)
    {
        var store = Setup(caseDir);
        var seed = store.Head("main");
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;

        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, Count = 0 }), "zero items");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, Count = WorkspaceBatchOptions.MaxItems + 1 }), "too many items");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, MaxParallelism = -1 }), "negative parallelism");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, MaxParallelism = WorkspaceBatchOptions.MaxParallelismLimit + 1 }),
            "parallelism above the limit");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "" }), "empty branch prefix");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "a b" }), "branch prefix with a space");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "a/b" }), "branch prefix with a separator");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = new string('x', 49) }), "overlong branch prefix");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, SourceBranch = " " }), "blank source branch");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = "work" }), "relative batch directory");
        Throws<DirectoryNotFoundException>(() => store.BeginWorkspaceBatch(new() { Directory = Path.Combine(caseDir, "missing") }), "missing batch directory");
        Throws<FileNotFoundException>(() => store.BeginWorkspaceBatch(new() { Directory = work, SourceBranch = "absent" }), "missing source branch");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = store.Root }), "batch directory at the store root");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = Path.Combine(store.Root, "nested") }), "batch directory inside the store");
        Throws<ArgumentNullException>(() => store.BeginWorkspaceBatch(null!), "null options");

        // A plan is validated once against the fixed source generation, before anything exists.
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().Write("missing/child", "x"u8)), "plan writing below a missing parent");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().Delete("missing")), "plan deleting an absent path");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().EditText("missing", "a", "b")), "plan editing an absent file");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().EditText("sub/f0", "base-0", "x", maxBytes: 2)), "plan text edit beyond maxBytes");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().EditText("sub/f0", "base-0", "x", maxBytes: 0)), "plan text edit with an empty budget");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().Write("sub/f0", "tiny"u8).EditText("sub/f0", "tiny", "x", maxBytes: 3)),
            "plan text edit beyond the length an earlier step wrote");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().Write("sub", "x"u8)), "plan writing over a directory");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().CreateDirectory("sub")), "plan creating an existing directory");
        Throws<ArgumentException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "bad" },
            new WorkspaceBatchPlan().Write("../escape", "x"u8)), "plan escaping the tree");
        Check(!Directory.EnumerateFileSystemEntries(work).Any(), "a rejected batch creates no directory");

        // An existing branch is never adopted: the batch only creates branches it owns.
        using (store.CreateLogicalWorkspace("taken-0", seed)) { }
        Throws<InvalidOperationException>(() => store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "taken" }),
            "existing branch name");
        Check(!Directory.EnumerateFileSystemEntries(work).Any(), "a branch collision creates no directory");

        // A branch that appears after the batch accepted its names is still refused by the phase, never adopted.
        using (var raced = store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "race" }))
        {
            using (store.CreateLogicalWorkspace("race-0", seed)) { }
            var report = Wait(raced.BranchAsync());
            Check(report is { Failed: 1, Completed: 1 } && raced.Items[0].Error!.Contains("already exists"),
                "a branch created after the batch was prepared fails its own item");
            Check(store.TryHead("race-0", out var kept) && kept == seed && store.TryHead("race-1", out _),
                "the existing branch stays untouched and the other items still branch");
            raced.Dispose();
            Check(store.TryHead("race-0", out _), "disposing the batch never deletes a branch it failed to create");
        }

        using var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "ok" });
        Check(batch.Source == seed && batch.Items.Count == 2 && Path.IsPathFullyQualified(batch.Directory) &&
              batch.Items.All(item => item.Path.StartsWith(batch.Directory, StringComparison.OrdinalIgnoreCase)) &&
              batch.Items.All(item => !Directory.Exists(item.Path)),
            "a batch owns one private directory and only prepares item paths");
        Check(batch.Items.Select(item => item.Branch).SequenceEqual(["ok-0", "ok-1"]), "one branch name per item");
        batch.Dispose();
        Check(!Directory.Exists(batch.Directory), "disposing an idle batch removes its empty private directory");
        batch.Dispose();
    }

    // Fixed source generation and one shared plan for every branch.
    private static void Branches(string caseDir)
    {
        var store = Setup(caseDir, 4);
        var seed = store.Head("main");
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        var plan = new WorkspaceBatchPlan()
            .CreateDirectory("notes")
            .WriteText("notes/readme", "shared plan")
            .Write("sub/f0", Encoding.UTF8.GetBytes("planned"))
            .EditText("sub/f1", "base-1", "edited-1", maxBytes: 64)
            .Delete("sub/f2");

        using var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 4, BranchPrefix = "lane" }, plan);
        var branched = Wait(batch.BranchAsync());
        Check(branched.AllCompleted && branched.Completed == 4 && branched.Total == 4 && branched.Elapsed > TimeSpan.Zero,
            "every branch is created in one bounded pass");
        Check(branched.Widths.Count > 0 && branched.Widths.All(width => width >= 1 && width <= 4), "branch rounds stay inside the width");
        Check(Enumerable.Range(0, 4).All(i => store.TryHead("lane-" + i, out var head) && head == seed),
            "every branch starts at the fixed source generation");

        // The plan is frozen once the batch owns it.
        Throws<InvalidOperationException>(() => plan.Write("sub/f1", "late"u8), "a plan attached to a batch is immutable");

        // Move the source branch after the batch pinned it: the batch keeps working from its own generation.
        using (var writer = store.Fork("main", Path.Combine(caseDir, "writer")))
        {
            File.WriteAllText(Path.Combine(writer.Root, "sub", "f1"), "moved");
            writer.Checkpoint();
            Check(store.Publish(writer, "main", seed).Published, "publish on the source branch");
            writer.Destroy();
        }
        Check(store.Head("main") != seed, "the source branch moved on");

        var planned = Wait(batch.PlanAsync());
        Check(planned.AllCompleted && planned.Completed == 4 && planned.Failed == 0,
            "the shared plan is applied to every branch");
        Check(batch.Items.All(item => item.State == WorkspaceBatchState.Planned && item.Head != seed) &&
              batch.Items.Select(item => item.Head).Distinct().Count() == 4,
            "every item advanced to its own generation");
        foreach (var item in batch.Items)
        {
            Check(store.Head(item.Branch) == item.Head, "each branch points at the head its item reported");
            var tree = store.Manifest(item.Head);
            Check(tree.GetEntry("notes/readme") != null && tree.GetEntry("sub/f2") == null &&
                  tree.GetEntry("sub/f3") is { Length: 6 },
                "each branch carries the shared plan built on the pinned source, not on the moved source branch");
            using var reader = new StreamReader(store.OpenRead(item.Head, "sub/f0"));
            Check(reader.ReadToEnd() == "planned", "the planned bytes are stored once per branch");
            using var edited = new StreamReader(store.OpenRead(item.Head, "sub/f1"));
            Check(edited.ReadToEnd() == "edited-1" && tree.GetEntry("sub/f1")!.Length == 8,
                "the planned text edit is applied with its own budget on every branch");
        }
        Throws<InvalidOperationException>(() => store.BeginWorkspaceBatch(new() { Directory = work, BranchPrefix = "lane" }, plan),
            "a plan cannot be shared by two batches");
    }

    // The pinned generation is held by a real collection root, not by an identifier in memory.
    private static void Anchor(string caseDir)
    {
        var store = Setup(caseDir);
        var seed = store.Head("main");
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "anchor" });
        Check(batch.Source == seed && store.TryHead(batch.Anchor, out var anchor) && anchor == seed,
            "the fixed source generation is held by a temporary anchor branch");

        // Move the source branch on and collect everything beyond the current roots: an identifier on its own would
        // be expired here, the anchor branch keeps the pinned generation and its data available.
        using (var writer = store.Fork("main", Path.Combine(caseDir, "writer")))
        {
            File.WriteAllText(Path.Combine(writer.Root, "sub", "f1"), "moved");
            writer.Checkpoint();
            Check(store.Publish(writer, "main", seed).Published, "publish on the source branch");
            writer.Destroy();
        }
        store.CollectGarbage(new() { KeepLast = 1 });
        Check(store.Head("main") != seed, "the source branch moved past the pinned generation");

        Check(Wait(batch.BranchAsync()) is { AllCompleted: true },
            "branches still start from the pinned generation after a collection");
        Check(Wait(batch.ForkAsync()) is { AllCompleted: true } && batch.Items.All(item => Directory.Exists(item.Path) && item.Workspace != null),
            "workspaces still materialize from the pinned generation after a collection");
        batch.Dispose();
        Check(!store.TryHead(batch.Anchor, out _), "disposing the batch retires the anchor branch");
    }

    // The whole sequence: branch, fork, edit, checkpoint and release, with independent writable workspaces.
    private static void Workflow(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 3, BranchPrefix = "flow", MaxParallelism = 2 });
        var reports = Wait(batch.RunAsync((item, token) =>
        {
            File.WriteAllText(Path.Combine(item.Path, "sub", "f0"), "item-" + item.Index);
            Check(Directory.Exists(item.Path) && item.Workspace != null, "the edit callback owns a materialized workspace");
            return ValueTask.CompletedTask;
        }));
        Check(reports.Select(report => report.Phase).SequenceEqual(["branch", "fork", "edit", "checkpoint", "release"]),
            "a full run reports every phase in order");
        Check(reports.All(report => report.AllCompleted && report.Widths.Count > 0 && report.Elapsed >= TimeSpan.Zero),
            "every phase completed inside its own adaptive round");
        Check(reports.SelectMany(report => report.Widths).All(width => width >= 1 && width <= 2),
            "no round ever exceeds the configured parallelism");
        var checkpoint = reports.Single(report => report.Phase == "checkpoint");
        Check(checkpoint.ChangedPaths == 3 && checkpoint.Items.All(item => item is { ChangedPaths: 1, Skipped: false, Failed: false }),
            "each workspace checkpoints exactly its own edit");
        var release = reports.Single(report => report.Phase == "release");
        Check(release.Items.All(item => item.Released && item.State == WorkspaceBatchState.Checkpointed),
            "the release phase settles every item");
        Check(batch.Items.All(item => item is { Released: true, State: WorkspaceBatchState.Checkpointed, Workspace: null } &&
              item.Checkpoint is { ChangedPaths: 1 } && item.Elapsed > TimeSpan.Zero),
            "every lease is disposed and no item keeps a workspace");
        Check(batch.Items.All(item => !Directory.Exists(item.Path)) && !store.TryHead("flow-0", out _) && !store.TryHead("flow-2", out _) &&
              !Directory.EnumerateFileSystemEntries(batch.Directory).Any(),
            "a released batch leaves no work directory and no branch behind");
        Check(batch.Items.All(item => store.Manifest(item.Head).GetEntry("sub/f1") != null),
            "every checkpoint kept the untouched siblings");
        for (int i = 0; i < batch.Items.Count; i++)
        {
            using var reader = new StreamReader(store.OpenRead(batch.Items[i].Head, "sub/f0"));
            Check(reader.ReadToEnd() == "item-" + i, "each branch holds only its own edit");
        }
    }

    // One failing item keeps its error, releases its lease and never fails its neighbours.
    private static void Failure(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 3, BranchPrefix = "fail", DeleteBranches = false });
        var reports = Wait(batch.RunAsync((item, token) =>
            item.Index == 1 ? throw new InvalidOperationException("edit failed on purpose") : ValueTask.CompletedTask));
        var edit = reports.Single(report => report.Phase == "edit");
        Check(edit is { Failed: 1, Skipped: 0 } && edit.FirstError!.Contains("edit failed on purpose"),
            "a failing item is reported without failing its neighbours");
        Check(edit.Items.Single(item => item.Index == 1) is { Failed: true, State: WorkspaceBatchState.Failed },
            "the failing item is marked failed in the report");
        Check(batch.Items[1] is { State: WorkspaceBatchState.Failed, Released: true, Workspace: null } &&
              batch.Items[1].Error!.Contains("edit failed on purpose"),
            "the failing item keeps its error and still loses its lease");
        Check(batch.Items[0].Checkpoint is { ChangedPaths: 0 } && batch.Items[2].State == WorkspaceBatchState.Checkpointed,
            "the surviving items keep running through the remaining phases");
        Check(batch.Items.All(item => !Directory.Exists(item.Path)) && batch.Items.All(item => item.Released),
            "a failed run releases every work directory");
        Check(store.TryHead("fail-0", out _) && store.TryHead("fail-1", out _) && store.TryHead("fail-2", out _),
            "an explicitly kept batch retires no branch");
        batch.Dispose();
    }

    // Cancellation skips the rounds it never started, keeps every stage and still releases every lease.
    private static void Cancellation(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using (var cts = new CancellationTokenSource())
        using (var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 4, BranchPrefix = "cancel", MaxParallelism = 1 }))
        {
            var reports = Wait(batch.RunAsync((item, token) =>
            {
                File.WriteAllText(Path.Combine(item.Path, "sub", "f0"), "cancel-" + item.Index);
                if (item.Index == 0) cts.Cancel();
                return ValueTask.CompletedTask;
            }, cts.Token));
            var edit = reports.Single(report => report.Phase == "edit");
            Check(edit.Cancelled && edit.Skipped == 3 && edit.Completed == 1,
                "cancellation stops the round loop after the item that cancelled it");
            Check(batch.Items[0].State == WorkspaceBatchState.Forked && batch.Items.Skip(1).All(item => item.State == WorkspaceBatchState.Forked),
                "a skipped phase changes no stage");
            Check(reports.Single(report => report.Phase == "release") is { AllCompleted: true } &&
                  batch.Items.All(item => item.Released && item.Workspace == null && !Directory.Exists(item.Path)),
                "a cancelled run still releases every lease and every work directory");
            Check(batch.Items.All(item => !store.TryHead(item.Branch, out _)), "a cancelled run still retires its branches");
        }

        // A token cancelled before the phase touches nothing, and the batch stays usable afterwards.
        var pre = new CancellationTokenSource();
        pre.Cancel();
        using (var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "pre" }))
        {
            var skipped = Wait(batch.BranchAsync(pre.Token));
            Check(skipped is { Cancelled: true, Skipped: 2, Completed: 0 } && !Directory.EnumerateFileSystemEntries(batch.Directory).Any() &&
                  !store.TryHead("pre-0", out _),
                "a pre-cancelled phase creates nothing");
            var branched = Wait(batch.BranchAsync());
            Check(branched.AllCompleted && branched.Completed == 2 && store.TryHead("pre-0", out _),
                "the same batch still runs after a cancelled phase");
        }
        pre.Dispose();
    }

    // One phase owns every lease: overlapping phases, a concurrent run and disposal are refused, not queued.
    private static void Exclusive(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 1, BranchPrefix = "excl", MaxParallelism = 1 });
        Check(Wait(batch.BranchAsync()).AllCompleted && Wait(batch.ForkAsync()).AllCompleted, "one item is materialized");

        var running = Task.Run(() => batch.EditAsync((item, token) =>
        {
            entered.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("callback barrier");
            // A callback runs inside a phase, so it cannot dispose or release its own batch either.
            Throws<InvalidOperationException>(() => batch.Dispose(), "dispose from inside a callback");
            Throws<InvalidOperationException>(() => Wait(batch.ReleaseAsync()), "release from inside a callback");
            return ValueTask.CompletedTask;
        }));
        Check(entered.Wait(TimeSpan.FromSeconds(10)), "the edit callback is running");
        Throws<InvalidOperationException>(() => Wait(batch.ForkAsync()), "a phase refuses to overlap a running phase");
        Throws<InvalidOperationException>(() => Wait(batch.RunAsync()), "a run refuses to overlap a running phase");
        Throws<InvalidOperationException>(() => batch.Dispose(), "dispose refuses while a phase is in flight");
        resume.Set();
        Check(Wait(running).AllCompleted, "the running phase finished despite the refused calls");
        Check(batch.Items[0].Workspace != null && !batch.Items[0].Released, "the running phase kept its lease");
        batch.Dispose();
        Check(batch.Items[0] is { Released: true, Workspace: null } && !Directory.Exists(batch.Items[0].Path),
            "disposing after the phase releases the lease");
        batch.Dispose();
    }

    // A batch abandoned halfway with live leases settles them when it is disposed.
    private static void Abandon(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        var batch = store.BeginWorkspaceBatch(new() { Directory = work, Count = 2, BranchPrefix = "abandon" });
        Check(Wait(batch.BranchAsync()).AllCompleted && Wait(batch.ForkAsync()).AllCompleted &&
              batch.Items.All(item => item.Workspace != null && !item.Released),
            "an abandoned batch holds live leases");
        string directory = batch.Directory;
        batch.Dispose();
        Check(batch.Items.All(item => item.Workspace == null && item.Released) && batch.Items.All(item => !Directory.Exists(item.Path)),
            "disposing an abandoned batch releases every lease and work directory");
        Check(!store.TryHead("abandon-0", out _) && !store.TryHead("abandon-1", out _),
            "disposing an abandoned batch retires its branches");
        Throws<ObjectDisposedException>(() => Wait(batch.ForkAsync()), "a disposed batch refuses further phases");
        batch.Dispose();
        Check(!Directory.Exists(directory), "disposing an abandoned batch twice is harmless");

        // A released batch never touches a branch that someone created again under the same name.
        var retired = store.BeginWorkspaceBatch(new() { Directory = work, Count = 1, BranchPrefix = "again" });
        Check(Wait(retired.BranchAsync()).AllCompleted && Wait(retired.ReleaseAsync()).AllCompleted && !store.TryHead("again-0", out _),
            "releasing an item retires its branch");
        using (store.CreateLogicalWorkspace("again-0", retired.Source)) { }
        retired.Dispose();
        Check(store.TryHead("again-0", out var recreated) && recreated == retired.Source,
            "disposing a released batch keeps a branch that was created again under the same name");
    }

    // Widths are bounded by the options and recorded per round; the default adapts on its own.
    private static void Adaptive(string caseDir)
    {
        var store = Setup(caseDir);
        string work = Directory.CreateDirectory(Path.Combine(caseDir, "work")).FullName;
        using (var sequential = store.BeginWorkspaceBatch(new() { Directory = work, Count = 4, BranchPrefix = "one", MaxParallelism = 1 }))
        {
            Check(sequential.Width == 1, "a fixed width of one starts at one");
            var reports = Wait(sequential.RunAsync());
            Check(reports.All(report => report.Widths.Count > 0 && report.Widths.All(width => width == 1)) &&
                  reports.All(report => report.PeakWidth == 1),
                "a configured width of one is never widened");
        }

        using (var wide = store.BeginWorkspaceBatch(new() { Directory = work, Count = 8, BranchPrefix = "wide", MaxParallelism = 4 }))
        {
            Check(wide.Width is >= 1 and <= 4, "the adaptive width starts inside the configured bound");
            var reports = Wait(wide.RunAsync());
            var widths = reports.SelectMany(report => report.Widths).ToArray();
            Check(widths.Length >= reports.Count && widths.All(width => width is >= 1 and <= 4),
                "every recorded width stays inside the configured bound");
            Check(reports.All(report => report.PeakWidth >= 1 && report.AllCompleted),
                "each phase reports its own peak width and completes");
            Check(widths.Sum() >= 8, "the rounds together covered every item");
        }

        using (var fixedWidth = store.BeginWorkspaceBatch(new() { Directory = work, Count = 7, BranchPrefix = "fixed",
            MaxParallelism = 3, AdaptiveParallelism = false }))
        {
            var reports = Wait(fixedWidth.RunAsync());
            Check(reports.All(r => r.AllCompleted && r.Widths.SequenceEqual(new[] { 3, 3, 1 })),
                "fixed scheduling fills every round except the tail");
        }

        using (var adaptive = store.BeginWorkspaceBatch(new() { Directory = work, Count = 3, BranchPrefix = "auto" }))
        {
            Check(adaptive.Width >= 1, "the default width is adaptive but positive");
            var reports = Wait(adaptive.RunAsync());
            Check(reports.All(report => report.AllCompleted && report.Widths.All(width => width >= 1)) &&
                  reports.Sum(report => report.Total) >= 3,
                "the default adaptive width completes the batch");
        }
    }

    private static SnapshotStore Setup(string root, int count = 3)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source", "sub")).FullName;
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(source, $"f{i}"), $"base-{i}");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        store.Initialize("main", Path.GetDirectoryName(source)!);
        return store;
    }

    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    private static string Case(string parent, string name) =>
        Directory.CreateDirectory(Path.Combine(parent, name)).FullName;

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception e) { throw new Exception($"Workspace batch: {message}: expected {typeof(T).Name}, got {e.GetType().Name}"); }
        throw new Exception($"Workspace batch: {message}: no exception");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("Workspace batch: " + label);
        Console.WriteLine("PASS workspace batch: " + label);
    }
}
