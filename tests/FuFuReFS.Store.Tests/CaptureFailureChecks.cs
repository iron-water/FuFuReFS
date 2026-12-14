using FuFuReFS;
using FuFuReFS.Store;

internal static class CaptureFailureChecks
{
    internal static void Run(string root, bool native)
    {
        string empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
        string work = Path.Combine(root, "work");
        int visited = 0;
        string first = "";
        Action<string>? inject = null;
        var store = SnapshotStore.Open(Path.Combine(root, "db"), new()
        {
            CollectTimings = true,
            CloneOptions = new() { MaxParallelism = 4 },
            Policy = file =>
            {
                // All entries are root files. Use the next enumeration callback as a barrier after one hash batch.
                if (++visited == 1) first = Path.Combine(work, file);
                if (visited == 257 && inject != null)
                    Task.Run(() => inject(first)).GetAwaiter().GetResult();
                return EntryPolicy.Track;
            }
        });
        var seed = store.Initialize("main", empty);
        using var ws = store.Fork(seed, work);
        var data = new byte[8199];
        for (int i = 0; i < 257; i++) File.WriteAllBytes(Path.Combine(work, $"f{i}"), data);
        using var cancel = new CancellationTokenSource();
        Fail("same-length rewrite with restored timestamp", file =>
        {
            var stamp = File.GetLastWriteTimeUtc(file);
            using (var stream = File.OpenWrite(file)) stream.WriteByte(42);
            File.SetLastWriteTimeUtc(file, stamp);
        });
        Fail("same-name replacement", file =>
        {
            string replacement = Path.Combine(root, "replacement");
            var other = new byte[data.Length];
            other[^1] = 1;
            File.WriteAllBytes(replacement, other);
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(file));
            File.Move(replacement, file, overwrite: true);
        });
        Fail("truncation", file => File.WriteAllBytes(file, []));
        Fail("mid-scan cancellation", _ => cancel.Cancel(), cancel.Token);
        inject = null;
        var saved = ws.Checkpoint();
        var live = ReFS.CaptureManifest(work, hashContents: true);
        if (saved.HashedFiles != 257 || store.Manifest(saved.Id).RootHash != live.RootHash)
            throw new Exception("Retry did not capture the complete tree.");
        ws.Destroy();
        if (native) CheckQueuedLink(root);

        void Fail(string label, Action<string> action, CancellationToken token = default)
        {
            visited = 0;
            inject = action;
            store.TakeTimings();
            try { ws.Checkpoint(token); throw new Exception("Unexpectedly published after " + label); }
            catch (OperationCanceledException e) when (token.IsCancellationRequested && e.CancellationToken == token) { }
            catch (IOException) when (!token.IsCancellationRequested) { }
            var phases = store.TakeTimings();
            if (visited != 257 || phases.Single(t => t.Phase == StorePhase.Scan).HashedBytes < 256L * data.Length ||
                !token.IsCancellationRequested && !phases.Any(t => t.Phase == StorePhase.Save) ||
                ws.Current != seed || store.Head("main") != seed ||
                Directory.GetDirectories(Path.Combine(store.Root, "generations")).Length != 1)
                throw new Exception("Failed capture changed state or left staging data after " + label);
            File.WriteAllBytes(first, data);
            Console.WriteLine("PASS capture preserves pointers and removes partial data after " + label);
        }
    }

    private static void CheckQueuedLink(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
        for (int i = 0; i < 8; i++) File.WriteAllText(Path.Combine(source, "entry" + i), "same");
        string moved = Path.Combine(root, "original");
        string? queued = null;
        int count = 0;
        var store = SnapshotStore.Open(Path.Combine(root, "link-db"), new()
        {
            CollectTimings = true,
            CloneOptions = new() { MaxParallelism = 4 },
            Policy = file =>
            {
                if (++count == 1) queued = Path.Combine(source, file);
                if (count == 8)
                {
                    // A following open would see the same file ID, length, timestamp and contents through the link.
                    File.Move(queued!, moved);
                    File.CreateSymbolicLink(queued!, moved);
                }
                return EntryPolicy.Track;
            }
        });
        try { store.Initialize("main", source); throw new Exception("Queued link was followed"); }
        catch (Exception e) when (e is UnauthorizedAccessException || (e.HResult & 0xffff) == 1314)
        {
            if (!File.Exists(moved) || File.Exists(queued)) throw;
            Console.WriteLine("SKIP queued link test (symbolic link creation unavailable)");
            return;
        }
        catch (IOException e) when (e.Message.Contains("through links")) { }
        if (count < 8 || store.TryHead("main", out _) || store.TakeTimings().Any(t => t.Phase == StorePhase.Save))
            throw new Exception("A queued file became a link without aborting the scan");
        Console.WriteLine("PASS queued link to the same identity is rejected before staging");
    }
}
