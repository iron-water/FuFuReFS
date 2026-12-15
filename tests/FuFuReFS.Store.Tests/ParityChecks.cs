using FuFuReFS;
using FuFuReFS.Store;
using System.Security.Cryptography;

internal static class ParityChecks
{
    internal static void Run(string root, bool native)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string db = Path.Combine(root, "store");
        int size = (8 << 20) + 31;
        byte[] bytes = new byte[size];
        new Random(41).NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(source, "big"), bytes);
        File.WriteAllText(Path.Combine(source, "small"), "a");
        var store = SnapshotStore.Open(db, new() { CollectTimings = true, MaxLogicalBytes = size + 1, CloneOptions = new() { MaxParallelism = 2 } });
        var seed = store.Initialize("main", source);
        using var w = store.Fork(seed, Path.Combine(root, "work"));
        string file = Path.Combine(w.Root, "big");
        var stamp = File.GetLastWriteTimeUtc(file);
        bytes[^1] ^= 1;
        using (var edit = File.OpenWrite(file)) { edit.Position = size - 1; edit.WriteByte(bytes[^1]); }
        File.SetLastWriteTimeUtc(file, stamp);
        store.TakeTimings();
        Check(w.InspectChanges().Changes.Count == 1 && !store.TakeTimings().Any(t => t.Phase == StorePhase.Save), "preview never stages");
        var first = w.Checkpoint();
        var phases = store.TakeTimings();
        Check(first.ChangedPaths == 1 && (!native || (first.Incremental && first.HashedFiles == 1)) &&
            phases.Single(t => t.Phase == StorePhase.Scan).HashedBytes >= size &&
            phases.Single(t => t.Phase == StorePhase.Save).HashedBytes == size, "both payloads hashed including tail");
        Verify(first.Id);
        using (var edit = File.OpenWrite(file)) edit.WriteByte(bytes[0]);
        var same = w.Checkpoint();
        Check(!File.Exists(Path.Combine(db, "generations", same.Id.Value, "files", "big")), "identical dirty bytes keep previous owner");
        Verify(same.Id);
        bytes[7] ^= 2;
        var replacement = Path.Combine(root, "replacement");
        File.WriteAllBytes(replacement, bytes);
        File.Move(replacement, file, true);
        var replaced = w.Checkpoint();
        Verify(replaced.Id);
        // This file now fits by itself, but the tree is one byte over budget.
        using (var edit = File.OpenWrite(file)) edit.SetLength(size + 1);
        try { w.Checkpoint(); throw new Exception("Expected a size limit failure"); }
        catch (NotSupportedException) { }
        Check(w.Current == replaced.Id && !Directory.EnumerateDirectories(Path.Combine(db, "generations"), "*.building").Any(),
            "failed publication discards speculative stage");
        using (var edit = File.OpenWrite(file)) edit.SetLength(size);
        Verify(w.Checkpoint().Id);
        w.Destroy();
        if (native)
        {
            Rotation(root);
            CheckRedirectedParent(root);
        }

        void Verify(GenerationId id)
        {
            using var read = SnapshotStore.Open(db).OpenRead(id, "big");
            Check(SHA256.HashData(read).SequenceEqual(SHA256.HashData(bytes)), "reopened generation matches independent SHA-256");
        }
    }

    private static void CheckRedirectedParent(string root)
    {
        string source = Path.Combine(root, "parents");
        string folder = Directory.CreateDirectory(Path.Combine(source, "folder")).FullName;
        // Under one cluster: the copy must check the path itself, not rely on rotation preflight.
        File.WriteAllText(Path.Combine(folder, "tiny"), "payload");
        var store = SnapshotStore.Open(Path.Combine(root, "parent-db"));
        var seed = store.Initialize("main", source);
        string work = Path.Combine(root, "parent-work");
        string parent = Path.Combine(store.Root, "generations", seed.Value, "files", "folder");
        string moved = Path.Combine(root, "moved");
        Directory.Move(parent, moved);
        try { Directory.CreateSymbolicLink(parent, moved); }
        catch (Exception e) when (e is UnauthorizedAccessException || (e.HResult & 0xffff) == 1314)
        {
            Directory.Move(moved, parent);
            Console.WriteLine("SKIP redirected parent (symbolic link creation unavailable)");
            return;
        }
        try
        {
            try { using var bad = store.Fork(seed, work); throw new Exception("Followed a redirected parent"); }
            catch (IOException e) when (e.Message.Contains("through links")) { }
            Check(!Directory.Exists(work) && File.ReadAllText(Path.Combine(moved, "tiny")) == "payload",
                "fork rejects an intermediate link without touching its target");
        }
        finally
        {
            Directory.Delete(parent);
            Directory.Move(moved, parent);
        }
        using var retry = store.Fork(seed, work);
        retry.Destroy();
    }

    private static void Rotation(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "siblings")).FullName;
        string work = Path.Combine(root, "target");
        int cluster = checked((int)ReFS.Probe(root).ClusterBytes);
        for (int i = 0; i < 24; i++) File.WriteAllBytes(Path.Combine(source, $"f{i}"), new byte[cluster]);
        var store = SnapshotStore.Open(Path.Combine(root, "batch"));
        var seed = store.Initialize("base", source);
        using (var w = store.Fork(seed, work)) w.Destroy();
        var path = Path.Combine(store.Root, "generations", seed.Value, "files", "f7");
        var stamp = File.GetLastWriteTimeUtc(path);
        File.Move(path, Path.Combine(root, "old-id"));
        File.WriteAllBytes(path, new byte[cluster]);
        File.SetLastWriteTimeUtc(path, stamp);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try { using var bad = store.Fork(seed, work); throw new Exception("Batch accepted replaced source"); }
        catch (InvalidDataException e) when (e.Message.Contains("rotation state")) { }
        Check(!Directory.Exists(work), "batch reservation rejects changed source identity");
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS parity " + label);
    }
}
