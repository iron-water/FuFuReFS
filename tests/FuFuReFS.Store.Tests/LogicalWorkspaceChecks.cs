using FuFuReFS.Store;

internal static class LogicalWorkspaceChecks
{
    internal static void Run(string root, bool native)
    {
        Observe(Path.Combine(root, "observe"));
        Materialize(Path.Combine(root, "materialize"));
        Reuse(Path.Combine(root, "reuse"));
        Exclusive(Path.Combine(root, "exclusive"));
        Conflict(Path.Combine(root, "conflict"));
        PublishDiscard(Path.Combine(root, "publish"));
        Pool(Path.Combine(root, "pool"), native);
        Handoff(Path.Combine(root, "handoff"));
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new Exception("Logical workspace: " + message);
        Console.WriteLine("PASS logical workspace: " + message);
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Logical workspace: " + message);
    }

    private static SnapshotStore Setup(string root, int count = 2)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source", "sub")).FullName;
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(source, $"f{i}"), $"base-{i}");
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        store.Initialize("main", Path.GetDirectoryName(source)!);
        return store;
    }

    private static void Observe(string root)
    {
        var store = Setup(root);
        var seed = store.Head("main");
        string path = Path.Combine(root, "work");
        using var logical = store.OpenLogicalWorkspace("main");
        Check(logical.Head == seed && logical.ExecutionRoot == null, "observation holds no execution directory");
        using (var reader = new StreamReader(logical.OpenRead("sub/f0")))
            Check(reader.ReadToEnd() == "base-0" && logical.Manifest().FileCount == 2, "logical reads serve the observed generation");
        Throws<InvalidOperationException>(() => logical.PublishExecution(), "publish before materializing");
        Throws<InvalidOperationException>(() => logical.DiscardExecution(), "discard before materializing");
        Throws<InvalidOperationException>(() => logical.TakeWorkspace(), "take before materializing");
        using (var batch = logical.BeginChanges())
        {
            batch.CreateDirectory("notes");
            batch.Write("sub/f0", "virtual"u8);
            var first = batch.Commit();
            Check(first.Published && logical.Head == first.Head && store.Head("main") == first.Head,
                "a logical batch publishes without a workspace directory");
        }
        using var stale = logical.BeginChanges();
        using (var rival = store.OpenLogicalWorkspace("main"))
        using (var batch = rival.BeginChanges())
        {
            batch.Write("sub/f1", "rival"u8);
            var won = batch.Commit();
            var lost = stale.Commit();
            Check(won.Published && !lost.Published && lost.Head == won.Head && logical.Head != won.Head,
                "a stale logical batch fails without rebasing");
        }
        Check(logical.Refresh() == store.Head("main") && logical.Manifest().GetEntry("notes") != null &&
            !Directory.Exists(path) && !Directory.EnumerateFiles(Path.Combine(store.Root, "workspaces"), "*.json").Any(),
            "refreshing observes the branch without creating workspace files");
        using (var reader = new StreamReader(logical.OpenRead("sub/f0")))
            Check(reader.ReadToEnd() == "virtual", "committed logical bytes are readable");
    }

    private static void Materialize(string root)
    {
        var store = Setup(root);
        using var logical = store.OpenLogicalWorkspace("main");
        string path = Path.Combine(root, "work");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Throws<OperationCanceledException>(() => logical.GetExecutionRoot(path, cancel.Token), "cancelled materialization");
        }
        Check(logical.ExecutionRoot == null && !Directory.Exists(path), "a cancelled request creates nothing");
        using (var rival = store.OpenLogicalWorkspace("main"))
        using (var batch = rival.BeginChanges())
        {
            batch.Write("sub/f1", "remote"u8);
            Check(batch.Commit().Published, "a rival publishes");
        }
        Throws<InvalidOperationException>(() => logical.GetExecutionRoot(path), "a stale observation materializes");
        Check(logical.ExecutionRoot == null && !Directory.Exists(path), "materialization is refused until the branch is refreshed");
        Check(logical.Refresh() == store.Head("main") && logical.GetExecutionRoot(path) == path &&
            logical.ExecutionRoot == path && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "base-0" &&
            File.ReadAllText(Path.Combine(path, "sub", "f1")) == "remote",
            "the execution root is delivered on demand at the observed generation");
        logical.DiscardExecution();
        Check(logical.ExecutionRoot == null && !Directory.Exists(path), "discard retires the delivered directory");
    }

    private static void Reuse(string root)
    {
        var store = Setup(root);
        var seed = store.Head("main");
        using var logical = store.OpenLogicalWorkspace("main");
        string path = Path.Combine(root, "work");
        string first = logical.GetExecutionRoot(path);
        File.WriteAllText(Path.Combine(first, "sub", "f0"), "local");
        File.WriteAllText(Path.Combine(first, "scratch"), "uncommitted");
        Check(logical.GetExecutionRoot(path + Path.DirectorySeparatorChar) == first &&
            File.ReadAllText(Path.Combine(first, "sub", "f0")) == "local" &&
            File.ReadAllText(Path.Combine(first, "scratch")) == "uncommitted" && logical.Head == seed,
            "the same path reuses its files and uncommitted edits");
        logical.DiscardExecution();
        Check(logical.ExecutionRoot == null && !Directory.Exists(path) && store.Head("main") == seed,
            "discarding unpublished edits leaves the branch untouched");
    }

    private static void Exclusive(string root)
    {
        var store = Setup(root);
        using var logical = store.OpenLogicalWorkspace("main");
        string path = Path.Combine(root, "work"), other = Path.Combine(root, "other");
        string execution = logical.GetExecutionRoot(path);
        Throws<InvalidOperationException>(() => logical.GetExecutionRoot(other), "a second execution path");
        Throws<InvalidOperationException>(() => logical.Manifest(), "logical reads during materialization");
        Throws<InvalidOperationException>(() => logical.BeginChanges(), "logical edits during materialization");
        Throws<InvalidOperationException>(() => logical.Refresh(), "refreshing during materialization");
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
            Throws<OperationCanceledException>(() => store.Fork("main", path, cancel.Token), "the execution lease is exclusive");
        Check(logical.ExecutionRoot == execution && !Directory.Exists(other) && File.Exists(Path.Combine(execution, "sub", "f0")),
            "a materialized session is exclusive");
        logical.DiscardExecution();
    }

    private static void Conflict(string root)
    {
        var store = Setup(root);
        using var logical = store.OpenLogicalWorkspace("main");
        var observed = logical.Head;
        string path = Path.Combine(root, "work");
        logical.GetExecutionRoot(path);
        File.WriteAllText(Path.Combine(path, "sub", "f0"), "local");
        using (var rival = store.OpenLogicalWorkspace("main"))
        using (var batch = rival.BeginChanges())
        {
            batch.Write("sub/f1", "remote"u8);
            Check(batch.Commit().Published, "a competing writer advances the branch");
        }
        var result = logical.PublishExecution();
        Check(!result.Published && result.Head == store.Head("main") && logical.Head == observed &&
            Directory.Exists(path) && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "local" &&
            logical.ExecutionRoot == path, "a stale publish preserves the local checkpoint and files");
        using var taken = logical.TakeWorkspace();
        Check(logical.ExecutionRoot == null, "the conflicted session hands over its directory");
        Throws<ObjectDisposedException>(() => logical.Manifest(), "the transferred session is closed");
        taken.Dispose();
        using (var recovered = store.OpenWorkspace(path))
        {
            Check(recovered.Base == observed && recovered.Current != observed &&
                File.ReadAllText(Path.Combine(path, "sub", "f0")) == "local" &&
                File.ReadAllText(Path.Combine(path, "sub", "f1")) == "base-1",
                "the delivered workspace keeps its local checkpoint for merge");
            recovered.Destroy();
        }
        using (var text = new StreamReader(store.OpenRead(store.Head("main"), "sub/f1")))
            Check(text.ReadToEnd() == "remote" && !Directory.Exists(path), "the conflicting branch keeps the rival commit");
    }

    private static void PublishDiscard(string root)
    {
        var store = Setup(root);
        using var logical = store.OpenLogicalWorkspace("main");
        string path = Path.Combine(root, "work");
        logical.GetExecutionRoot(path);
        File.WriteAllText(Path.Combine(path, "sub", "f0"), "published");
        var result = logical.PublishExecution();
        Check(result.Published && result.Head == store.Head("main") && logical.Head == result.Head &&
            logical.ExecutionRoot == path && Directory.Exists(path), "explicit publish advances the branch and keeps the directory");
        File.WriteAllText(Path.Combine(path, "sub", "f1"), "local only");
        logical.DiscardExecution();
        Check(logical.ExecutionRoot == null && !Directory.Exists(path), "explicit discard retires the execution directory");
        using (var changed = new StreamReader(logical.OpenRead("sub/f0")))
        using (var untouched = new StreamReader(logical.OpenRead("sub/f1")))
            Check(changed.ReadToEnd() == "published" && untouched.ReadToEnd() == "base-1" && logical.Head == result.Head,
                "logical reads resume from the published head without the discarded edit");
    }

    private static void Pool(string root, bool native)
    {
        var store = Setup(root);
        using var pool = store.EnableWorkspaceReuse("main");
        using var logical = store.OpenLogicalWorkspace("main");
        string path = Path.Combine(root, "work");
        Check(logical.GetExecutionRoot(path) == path && pool.Snapshot() is { Built: 0, ColdRents: 1 },
            "a registered pool serves the first acquisition cold");
        File.WriteAllText(Path.Combine(path, "sub", "f0"), "local");
        logical.DiscardExecution();
        long cold = pool.Snapshot().ColdRents;
        Check(!Directory.Exists(path) && cold == 1 && (!native || pool.ReadyCount == 1),
            "discard returns the repaired tree to the registered pool");
        Check(logical.GetExecutionRoot(path) == path && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "base-0" &&
            pool.Snapshot().ColdRents == (native ? cold : cold + 1) && (!native || pool.Snapshot() is { Adopted: 1, Ready: 0 }),
            "the next acquisition reuses the parked tree");
        logical.DiscardExecution();
        Check(!Directory.Exists(path), "final discard frees the path");
    }

    private static void Handoff(string root)
    {
        var store = Setup(root);
        string path = Path.Combine(root, "work");
        var logical = store.OpenLogicalWorkspace("main");
        logical.GetExecutionRoot(path);
        File.WriteAllText(Path.Combine(path, "sub", "f0"), "handed off");
        var head = logical.Head;
        using var taken = logical.TakeWorkspace();
        Throws<ObjectDisposedException>(() => logical.Manifest(), "a taken session is closed");
        Check(taken.Root == path && taken.Base == head && taken.Current == head &&
            File.ReadAllText(Path.Combine(taken.Root, "sub", "f0")) == "handed off", "TakeWorkspace transfers the live writer");
        taken.Dispose();
        using (var reopened = store.OpenWorkspace(path))
        {
            Check(File.ReadAllText(Path.Combine(reopened.Root, "sub", "f0")) == "handed off", "the released directory reopens with its edits");
            reopened.Destroy();
        }
        Check(!Directory.Exists(path), "the recovered directory is still owned and destroyable");
        var session = store.OpenLogicalWorkspace("main");
        session.GetExecutionRoot(path);
        File.WriteAllText(Path.Combine(path, "sub", "f1"), "kept");
        session.Dispose();
        Check(Directory.Exists(path), "Dispose releases only the session lease");
        using (var recovered = store.OpenWorkspace(path))
        {
            Check(File.ReadAllText(Path.Combine(recovered.Root, "sub", "f1")) == "kept", "Dispose leaves the execution directory recoverable");
            recovered.Destroy();
        }
        Check(!Directory.Exists(path), "explicit destroy removes the recovered directory");
    }
}
