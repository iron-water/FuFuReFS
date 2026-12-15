using FuFuReFS;
using FuFuReFS.Store;

internal static class WarmReturnChecks
{
    internal static async Task Run(string root, bool native)
    {
        await Sequential(root, native);
        await NestedAsync(root);
        await MetadataAsync(root, native);
        await IdentityAsync(root);
        if (native)
        {
            await AdoptionAsync(root);
            await EmptyAdoptionAsync(root);
        }
    }

    // The original end-to-end flow: a private edit, an ignored entry, a replacement and a moved branch head.
    private static async Task Sequential(string root, bool native)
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
        if (native)
        {
            Check(pool.Snapshot().Advanced == 1, "advance during return is counted");
            File.WriteAllText(file, "changed again");
            var delta = last.Workspace.Checkpoint();
            Check(delta.Incremental && delta.HashedFiles == 1, "advanced lease keeps its incremental proof");
            Check(last.ReturnForReuse(), "advanced lease can be returned again");
            using var again = await pool.RentAsync(path);
            Check(again.FromWarmPool && File.ReadAllText(file) == "base", "next reuse after advance restores edits");
        }
        last.Dispose();
        using var reopened = s.OpenWorkspace(path);
        reopened.Destroy();
        writer.Destroy();
    }

    // Namespace changes inside a known directory are not content edits: they must discard the returned tree.
    private static async Task NestedAsync(string root)
    {
        var setup = Setup(root, "nested");
        using var pool = setup.Pool;
        string path = setup.Rent;
        using (var a = await pool.RentAsync(path))
        {
            File.WriteAllText(Path.Combine(path, "sub", "extra"), "leak");
            Check(!a.ReturnForReuse() && pool.ReadyCount == 0, "unknown entry in a known subdirectory forces discard");
        }
        using (var b = await pool.RentAsync(path))
        {
            Check(!File.Exists(Path.Combine(path, "sub", "extra")) && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "base",
                "next tenant cannot see a nested unknown entry");
            Directory.Delete(Path.Combine(path, "sub"), true);
            Check(!b.ReturnForReuse() && pool.ReadyCount == 0, "removed subdirectory forces discard");
        }
        using (var c = await pool.RentAsync(path))
        {
            Check(Directory.Exists(Path.Combine(path, "sub")) && File.ReadAllText(Path.Combine(path, "sub", "f0")) == "base",
                "next tenant gets the removed subdirectory back");
            Directory.CreateDirectory(Path.Combine(path, "added"));
            Check(!c.ReturnForReuse() && pool.ReadyCount == 0, "new directory forces discard");
        }
        using (var d = await pool.RentAsync(path))
            Check(!Directory.Exists(Path.Combine(path, "added")), "next tenant cannot see the new directory");
    }

    // Manifest attributes survive an edit; an alternate stream or a link never reaches the next tenant.
    private static async Task MetadataAsync(string root, bool native)
    {
        var setup = Setup(root, "metadata");
        using var pool = setup.Pool;
        string path = setup.Rent, top = Path.Combine(path, "top");
        bool kept;
        using (var a = await pool.RentAsync(path))
        {
            File.SetAttributes(top, FileAttributes.Hidden);
            kept = a.ReturnForReuse();
            Check(!native || kept, "attribute-only change is restored instead of discarding the tree");
        }
        using (var b = await pool.RentAsync(path))
        {
            Check(b.FromWarmPool == kept && File.ReadAllText(top) == "base" &&
                (File.GetAttributes(top) & FileAttributes.Hidden) == 0, "next tenant gets the manifest attributes back");
            using (var stream = new FileStream(top + ":hidden", FileMode.Create, FileAccess.Write)) stream.WriteByte(7);
            b.ReturnForReuse();
        }
        bool linked;
        using (var c = await pool.RentAsync(path))
        {
            Check(File.ReadAllText(top) == "base" && !HasStream(top, "hidden"), "an alternate stream never reaches the next tenant");
            linked = TryMountLink(path, setup.Source);
            if (linked) Check(!c.ReturnForReuse() && pool.ReadyCount == 0, "a link inside the tree forces discard");
            else
            {
                Console.WriteLine("SKIP warm return link check: junction creation unavailable");
                c.ReturnForReuse();
            }
        }
        if (!linked) return;
        using (var d = await pool.RentAsync(path))
            Check(!Directory.Exists(Path.Combine(path, "shared")) && !File.Exists(Path.Combine(path, "shared")),
                "next tenant cannot see the mounted link");
    }

    // A new directory entry with the same name, content, length and timestamp is still a different identity.
    private static async Task IdentityAsync(string root)
    {
        var setup = Setup(root, "identity");
        using var pool = setup.Pool;
        string path = setup.Rent, file = Path.Combine(path, "top");
        using (var a = await pool.RentAsync(path))
        {
            var stamp = File.GetLastWriteTimeUtc(file);
            File.Move(file, Path.Combine(setup.Root, "moved"));
            File.WriteAllText(file, "base");
            File.SetLastWriteTimeUtc(file, stamp);
            Check(!a.ReturnForReuse() && pool.ReadyCount == 0, "same content and timestamp do not hide a new identity");
        }
        using (var b = await pool.RentAsync(path))
            Check(File.ReadAllText(file) == "base" && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0,
                "next tenant gets a verified copy after a replacement");
    }

    // Adoption verifies the whole tree: a recycled entry touched after the return is dropped, never delivered.
    private static async Task AdoptionAsync(string root)
    {
        var setup = Setup(root, "adoption");
        using var pool = setup.Pool;
        string path = setup.Rent, file = Path.Combine(path, "top");
        using (var a = await pool.RentAsync(path))
        {
            File.WriteAllText(file, "leak");
            Check(a.ReturnForReuse() && pool.ReadyCount == 1, "a clean edit is recycled");
        }
        string entry = WarmEntries(setup.Store).Single();
        var stamp = File.GetLastWriteTimeUtc(Path.Combine(entry, "top"));
        File.WriteAllText(Path.Combine(entry, "top"), "evil");
        File.SetLastWriteTimeUtc(Path.Combine(entry, "top"), stamp);
        using (var b = await pool.RentAsync(path))
        {
            Check(!b.FromWarmPool && File.ReadAllText(file) == "base" && pool.ReadyCount == 0,
                "a recycled entry changed after return is dropped at adoption");
            b.Workspace.Destroy();
        }
        using (var c = await pool.RentAsync(path))
        {
            File.WriteAllText(file, "leak");
            Check(c.ReturnForReuse() && pool.ReadyCount == 1, "an untouched tree is recycled again");
        }
        File.WriteAllText(Path.Combine(WarmEntries(setup.Store).Single(), "extra"), "x");
        using (var d = await pool.RentAsync(path))
            Check(!d.FromWarmPool && !File.Exists(Path.Combine(path, "extra")) && File.ReadAllText(file) == "base",
                "a recycled entry with an unknown file is dropped at adoption");
    }

    private static async Task EmptyAdoptionAsync(string root)
    {
        string caseDir = Path.Combine(root, "empty-adoption");
        string source = Directory.CreateDirectory(Path.Combine(caseDir, "source")).FullName;
        string destination = Path.Combine(caseDir, "rent");
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"));
        store.Initialize("main", source);
        using var pool = new WarmPool(store, "main", new() { AutoRefill = false, Capacity = 1 });
        using (var first = await pool.RentAsync(destination))
            Check(first.ReturnForReuse(), "an empty tree is recyclable");
        using (var clean = await pool.RentAsync(destination))
            Check(clean.FromWarmPool && clean.ReturnForReuse(), "an empty tree survives repeated reuse");
        File.WriteAllText(Path.Combine(WarmEntries(store).Single(), "extra"), "leak");
        using var next = await pool.RentAsync(destination);
        Check(!next.FromWarmPool && !Directory.EnumerateFileSystemEntries(destination).Any() && pool.Snapshot().Evicted == 1,
            "an empty returned tree with a new file is discarded before delivery");
        next.Workspace.Destroy();
    }

    // One small case directory with its own store, pool and two entry tree.
    private static (string Root, string Source, SnapshotStore Store, WarmPool Pool, string Rent) Setup(string root, string name)
    {
        string caseDir = Path.Combine(root, name);
        Directory.CreateDirectory(caseDir);
        string src = Directory.CreateDirectory(Path.Combine(caseDir, "src")).FullName;
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        File.WriteAllText(Path.Combine(src, "top"), "base");
        File.WriteAllText(Path.Combine(src, "sub", "f0"), "base");
        var store = SnapshotStore.Open(Path.Combine(caseDir, "store"));
        store.Initialize("main", src);
        var pool = new WarmPool(store, "main", new() { AutoRefill = false, Capacity = 1 });
        return (caseDir, src, store, pool, Path.Combine(caseDir, "rent"));
    }

    /// <summary>Pool entries of every pool that used the default pool directory of <paramref name="store"/>.</summary>
    private static string[] WarmEntries(SnapshotStore store)
    {
        string baseDirectory = store.Root + ".warm";
        return Directory.Exists(baseDirectory)
            ? Directory.GetDirectories(baseDirectory, "entry-*", SearchOption.AllDirectories)
            : [];
    }

    private static bool HasStream(string file, string stream)
    {
        try
        {
            using var handle = new FileStream(file + ":" + stream, FileMode.Open, FileAccess.Read);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool TryMountLink(string workspace, string source)
    {
        try
        {
            var declared = SharedDependencies.Declare(SharedDependencies.ReadOnly("shared", source));
            // The mount is deliberately not disposed: the junction must stay inside the returned tree.
            var mount = SharedDependencies.Mount(workspace, declared["shared"], declared);
            return mount.IsJunction;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS warm return " + label);
    }
}
