using FuFuReFS.Store;
using System.Text.Json;

internal static class ReclaimChecks
{
    internal static async Task Run(string root, bool native)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string work = Path.Combine(root, "work"), db = Path.Combine(root, "store");
        File.WriteAllText(Path.Combine(source, "file"), "data");
        var store = SnapshotStore.Open(db);
        var seed = store.Initialize("main", source);
        using (var attached = store.Attach("main", source))
            Check(!attached.DestroyDeferred().Queued && Directory.Exists(source), "attached root survives");
        var small = SnapshotStore.Open(db, new() { MaxPendingReclaimBytes = 3 });
        using (var w = small.Fork(seed, work)) Check(!w.DestroyDeferred().Queued && !Directory.Exists(work), "byte limit fallback");
        using (var w = store.Fork(seed, work))
        {
            var receipt = w.DestroyDeferred();
            Check(!Directory.Exists(work) && (!native || receipt.Queued && receipt.LogicalBytes == 4), "path free before drain");
        }
        using (var next = store.Fork(seed, work))
        {
            Check((await store.DrainReclaimsAsync()).Count == 0 && File.Exists(Path.Combine(work, "file")), "replacement survives drain");
            next.Destroy();
        }
        if (!native) return;
        using (store.Fork(seed, work)) { }
        var state = Directory.GetFiles(Path.Combine(db, "workspaces"), "*.json").Single();
        using var binding = JsonDocument.Parse(File.ReadAllBytes(state));
        var identity = binding.RootElement.GetProperty("Identity").GetGuid();
        var target = Path.Combine(db, "reclaims", Guid.NewGuid().ToString("N"));
        string Intent(Guid id) => JsonSerializer.Serialize(new { Root = work, Identity = id, Bytes = 4 });
        File.WriteAllText(target + ".pending", Intent(identity));
        Directory.Move(work, target);
        var reopened = SnapshotStore.Open(db, new() { MaxPendingReclaims = 1 });
        using var replacement = reopened.Fork(seed, work);
        Check((await reopened.DrainReclaimsAsync()).Count == 0 && !Directory.Exists(target) && Directory.Exists(work), "recover interrupted move");
        Directory.CreateDirectory(target);
        File.WriteAllText(target + ".json", Intent(Guid.NewGuid()));
        Check((await reopened.DrainReclaimsAsync()).Count == 1 && Directory.Exists(target), "reject mismatched identity");
        Check(replacement.DestroyDeferred().Reason == "count-limit", "failed entry occupies queue slot");
        File.Delete(target + ".json");
        Directory.Delete(target);
        File.WriteAllText(target + ".pending", Intent(identity));
        Check((await reopened.DrainReclaimsAsync()).Count == 0 && !File.Exists(target + ".pending"), "aborted move recovery");

        // USN scan-free admission & strict byte-limit enforcement across in-place growth, new file, and new subdir
        var limitStore = SnapshotStore.Open(db, new() { MaxPendingReclaimBytes = 100 });
        using (var w = limitStore.Fork(seed, work))
        {
            File.WriteAllBytes(Path.Combine(work, "file"), new byte[50]);
            var r = w.DestroyDeferred();
            Check(r.Queued && r.LogicalBytes == 50, "usn reclaim admission tracks modified file length exactly");
        }
        Check((await limitStore.DrainReclaimsAsync()).Count == 0, "drain after usn modified file");
        using (var w = limitStore.Fork(seed, work))
        {
            File.WriteAllBytes(Path.Combine(work, "file"), new byte[120]);
            var r = w.DestroyDeferred();
            Check(!r.Queued && r.Reason == "byte-limit" && r.LogicalBytes == 120 && !Directory.Exists(work),
                "usn reclaim admission enforces byte-limit on in-place growth");
        }
        using (var w = limitStore.Fork(seed, work))
        {
            File.WriteAllBytes(Path.Combine(work, "added.bin"), new byte[100]);
            var r = w.DestroyDeferred();
            Check(!r.Queued && r.Reason == "byte-limit" && r.LogicalBytes == 104 && !Directory.Exists(work),
                "usn reclaim admission enforces byte-limit on new sibling file");
        }
        using (var w = limitStore.Fork(seed, work))
        {
            Directory.CreateDirectory(Path.Combine(work, "nested"));
            File.WriteAllBytes(Path.Combine(work, "nested", "big.bin"), new byte[110]);
            var r = w.DestroyDeferred();
            Check(!r.Queued && r.Reason == "byte-limit" && r.LogicalBytes == 114 && !Directory.Exists(work),
                "usn reclaim admission falls back to full scan on new subdirectory");
        }
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS reclaim " + label);
    }
}
