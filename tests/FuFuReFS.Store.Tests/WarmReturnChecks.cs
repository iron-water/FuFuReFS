using FuFuReFS;
using FuFuReFS.Store;

internal static class WarmReturnChecks
{
    internal static async Task Run(string root, bool native)
    {
        string src = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        for (int i = 0; i < 10; i++) File.WriteAllText(Path.Combine(src, $"f{i}"), "base");
        var s = SnapshotStore.Open(Path.Combine(root, "store"), new() { Policy = name =>
            name == "ignored" ? EntryPolicy.Exclude : EntryPolicy.Track });
        var seed = s.Initialize("main", src);
        using var pool = new WarmPool(s, "main", new() { AutoRefill = false, Capacity = 1 });
        string path = Path.Combine(root, "rent"), file = Path.Combine(path, "f0");
        using var a = await pool.RentAsync(path);
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "leak");
        File.SetLastWriteTimeUtc(file, time);
        a.Workspace.Checkpoint();
        bool kept = a.ReturnForReuse();
        Check(a.IsDisposed && !Directory.Exists(path) && (!native || kept), "returned lease is retired");
        using var b = await pool.RentAsync(path);
        Check(b.FromWarmPool == kept && File.ReadAllText(file) == "base", "same-length private edit removed");
        File.WriteAllText(Path.Combine(path, "ignored"), "secret");
        Check(!b.ReturnForReuse() && pool.ReadyCount == 0, "ignored entry forces discard");
        using var c = await pool.RentAsync(path);
        Check(!File.Exists(Path.Combine(path, "ignored")), "next tenant cannot see ignored data");
        File.Move(file, Path.Combine(root, "old"));
        File.WriteAllText(file, "base");
        Check(!c.ReturnForReuse(), "replacement forces discard");
        using var d = await pool.RentAsync(path);
        using var writer = s.Fork(seed, Path.Combine(root, "writer"));
        File.WriteAllText(Path.Combine(writer.Root, "f1"), "new head");
        writer.Checkpoint();
        Check(s.Publish(writer, "main", seed).Published, "concurrent head advance");
        bool advanced = d.ReturnForReuse();
        using var last = await pool.RentAsync(path);
        Check((!native || advanced && last.FromWarmPool) && File.ReadAllText(Path.Combine(path, "f1")) == "new head", "return follows head");
        last.Dispose();
        using var reopened = s.OpenWorkspace(path);
        reopened.Destroy();
        writer.Destroy();
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS warm return " + label);
    }
}
