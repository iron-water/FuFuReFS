using FuFuReFS;
using FuFuReFS.Store;

internal static class DeferredChecks
{
    internal static async Task Run(string root, bool native)
    {
        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }
        string P(string path) => Path.Combine(root, path);
        var source = Directory.CreateDirectory(P("source")).FullName;
        Directory.CreateDirectory(P("source/sub"));
        File.WriteAllText(P("source/hot"), "early");
        for (int i = 0; i < 16; i++) File.WriteAllText(P($"source/sub/f{i:00}"), $"payload{i}");
        using var release = new ManualResetEventSlim();
        using var copying = new ManualResetEventSlim();
        int visits = 0;
        var path = P("store");
        var store = SnapshotStore.Open(path);
        var id = store.Initialize("main", source);
        var paused = SnapshotStore.Open(path, new()
        {
            Policy = name =>
            {
                if (name == Path.Combine("sub", "f00") && Interlocked.Increment(ref visits) == 2)
                {
                    copying.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test did not release the copy.");
                }
                return EntryPolicy.Track;
            }
        });
        using var ws = paused.ForkDeferred(id, P("fork"), new() { InitialPaths = ["hot"], BatchSize = 1 });
        Task priority, beforeShell;
        try
        {
            Check(copying.Wait(TimeSpan.FromSeconds(5)) && ws.PendingFiles > 0 && Directory.Exists(P("fork/sub")), "directory skeleton returns before background fill");
            await ws.EnsureMaterializedAsync("hot");
            Check(File.ReadAllText(P("fork/hot")) == "early", "hot file available before fill");
            var stamp = File.GetLastWriteTimeUtc(P("fork/hot"));
            File.WriteAllText(P("fork/hot"), "later");
            File.SetLastWriteTimeUtc(P("fork/hot"), stamp);
            priority = ws.EnsureMaterializedAsync(Path.Combine("sub", "f15"));
            beforeShell = ws.GetExecutionRootAsync().AsTask();
            Check(!beforeShell.IsCompleted && !priority.IsCompleted, "pending paths and process root wait for bytes");
            try { await ws.EnsureMaterializedAsync("../escape"); throw new Exception("path escape"); }
            catch (ArgumentException) { Check(true, "reject non-relative hot path"); }
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await ws.WaitForReadyAsync(cancelled.Token); throw new Exception("cancelled wait returned success"); }
            catch (OperationCanceledException) { Check(true, "cancelling a waiter leaves background work alive"); }
        }
        finally { release.Set(); }
        await priority;
        Check(File.ReadAllText(P("fork/sub/f15")) == "payload15", "priority file is complete on return");
        await beforeShell;
        Check(ws.IsMaterialized && ws.PendingFiles == 0 && Directory.GetFiles(P("fork/sub")).Length == 16,
            "external process sees all files");
        var check = ws.Checkpoint();
        using (var saved = new StreamReader(paused.OpenRead(check.Id, "hot")))
            Check(check.ChangedPaths == 1 && saved.ReadToEnd() == "later" && File.ReadAllText(P("fork/hot")) == "later",
                "same-size, same-mtime hot edit survives background fill and checkpoint");
        ws.Dispose();
        Check(!store.DiscardIncompleteFork(P("fork")), "completed forks cannot be discarded as incomplete");
        using (var reopened = store.OpenWorkspace(P("fork"))) reopened.Destroy();
        using (var direct = store.ForkDeferred("main", P("barrier"), new() { BatchSize = 1 }))
        {
            var c = direct.Checkpoint();
            Check(c.ChangedPaths == 0 && store.Manifest(c.Id).FileCount == 17, "checkpoint blocks on incomplete files");
            if (native) Check(c is { Incremental: true, HashedFiles: 0 }, "clean deferred delivery avoids hashing the tree");
            direct.Destroy();
        }
        using (var doomed = store.ForkDeferred(id, P("doomed"), new() { BatchSize = 1 })) doomed.Destroy();
        Check(!Directory.Exists(P("doomed")), "destroy drains in-flight writers before cleanup");
        int failure = 0;
        var broken = SnapshotStore.Open(path, new()
        {
            Policy = name => name == Path.Combine("sub", "f00") && Interlocked.Increment(ref failure) == 2
                ? throw new IOException("injected copy failure") : EntryPolicy.Track
        });
        using (var failed = broken.ForkDeferred(id, P("failed")))
        {
            try { await failed.WaitForReadyAsync(); throw new Exception("Expected failure"); }
            catch (IOException) { Check(true, "copy failures reach waiters"); }
            try { failed.Checkpoint(); throw new Exception("saved partial tree"); }
            catch (IOException) { Check(failed.Current == id, "failed fill cannot advance checkpoints"); }
        }
        store.CollectGarbage(new() { KeepClosedWorkspaces = false });
        try { store.OpenWorkspace(P("failed")); throw new Exception("reopened incomplete fork"); }
        catch (IncompleteForkException) { Check(store.DiscardIncompleteFork(P("failed")) && !Directory.Exists(P("failed")), "explicit recovery of abandoned fork"); }
        visits = 0; copying.Reset(); release.Reset();
        using (var collision = paused.ForkDeferred(id, P("collision"), new() { InitialPaths = ["hot"], BatchSize = 1 }))
        {
            try
            {
                if (!copying.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                File.WriteAllText(P("collision/sub/f00"), "local");
            }
            finally { release.Set(); }
            try { await collision.GetExecutionRootAsync(); throw new Exception("accepted a colliding path"); }
            catch (IOException) { Check(!collision.IsMaterialized, "an unexpected early write cannot certify a partial tree"); }
        }
        Check(store.DetachIncompleteFork(P("collision")) && File.ReadAllText(P("collision/sub/f00")) == "local",
            "a failed fork can be detached without deleting uncoordinated edits");
        var backend = RefsWorkspaceBackend.Open(P("other-store"));
        await using var handle = await backend.ForkAsync(new() { Branch = "trunk", Source = source, Destination = P("backend"), Deferred = new() });
        await handle.EnsureMaterializedAsync("sub");
        Check(Directory.GetFiles(Path.Combine(await handle.GetExecutionRootAsync(), "sub")).Length == 16, "generic backend supports deferred access");
        await backend.DestroyAsync(handle);
    }
}
