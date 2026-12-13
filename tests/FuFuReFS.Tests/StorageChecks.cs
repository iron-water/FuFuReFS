using FuFuReFS;

// Sealed trees, rotating clone sources and the content-addressed store.
internal static partial class FeatureChecks
{
    internal static void Storage(DirectoryInfo fixture)
    {
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        var sealedTree = fixture.CreateSubdirectory("seal-tree");
        string sealedFile = Path.Combine(sealedTree.FullName, "data.txt");
        File.WriteAllText(sealedFile, "sealed");
        string sealFile = Path.Combine(fixture.FullName, "seal.state");
        ReFS.SealDirectory(sealedTree.FullName, sealFile);
        Check((File.GetAttributes(sealedFile) & FileAttributes.ReadOnly) != 0 && File.Exists(sealFile),
            "SealDirectory marks tree files read-only and records the outside seal file");
        ReFS.UnsealDirectory(sealedTree.FullName, sealFile);
        File.WriteAllText(sealedFile, "rewritten");
        Check((File.GetAttributes(sealedFile) & FileAttributes.ReadOnly) == 0 && File.ReadAllText(sealedFile) == "rewritten",
            "UnsealDirectory clears read-only so the tree is writable again");

        byte[] bytes = new byte[8192];
        new Random(7).NextBytes(bytes);
        string rotateSource = Path.Combine(fixture.FullName, "rotate.bin");
        File.WriteAllBytes(rotateSource, bytes);
        var pool = new RotatingCloneSource(rotateSource, fixture.CreateSubdirectory("pool-state").FullName, rotateAfter: 2);
        bool first = pool.CloneTo(Path.Combine(fixture.FullName, "clone-1.bin")).Rotated;
        bool second = pool.CloneTo(Path.Combine(fixture.FullName, "clone-2.bin")).Rotated;
        bool third = pool.CloneTo(Path.Combine(fixture.FullName, "clone-3.bin")).Rotated;
        Check(!first && !second && third && File.ReadAllBytes(Path.Combine(fixture.FullName, "clone-3.bin")).AsSpan().SequenceEqual(bytes),
            "RotatingCloneSource rotates only on the third CloneTo (rotateAfter: 2) and still yields the bytes");

        var treeA = fixture.CreateSubdirectory("store-a");
        var treeB = fixture.CreateSubdirectory("store-b");
        byte[] shared = new byte[4096];
        new Random(11).NextBytes(shared);
        var stamp = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        File.WriteAllBytes(Path.Combine(treeA.FullName, "shared.bin"), shared);
        File.WriteAllText(Path.Combine(treeA.FullName, "a.txt"), "a-only");
        File.SetLastWriteTimeUtc(Path.Combine(treeA.FullName, "a.txt"), stamp);
        treeA.CreateSubdirectory("empty");
        File.WriteAllBytes(Path.Combine(treeB.FullName, "shared.bin"), shared);
        File.WriteAllText(Path.Combine(treeB.FullName, "b.txt"), "b-only");
        var store = new ContentStore(fixture.CreateSubdirectory("store-root").FullName, rotateAfter: 2);
        string idA = store.Import(treeA.FullName), idB = store.Import(treeB.FullName);
        Check(store.GetReferenceCounts().Values.Order().SequenceEqual(new long[] { 1, 1, 2 }), "published manifests share exactly one blob");
        var view = store.OpenTree(idA);
        Check(view.Manifest.FileCount == 2 && view.Manifest.DirectoryCount == 1 &&
            view.Manifest.LogicalBytes == 4102 && store.Verify(idA) == 2, "tree metadata and distinct verified blobs agree");
        using (var stream = view.OpenRead("shared.bin"))
        {
            var direct = new byte[shared.Length];
            stream.ReadExactly(direct);
            Check(!stream.CanWrite && direct.AsSpan().SequenceEqual(shared), "direct blob access reads exact bytes without a checkout");
        }
        string slice = Path.Combine(fixture.FullName, "slice");
        var selected = view.Materialize(slice, new() { Include = ["a.txt", "empty"] });
        Check(selected.Files == 1 && !File.Exists(Path.Combine(slice, "shared.bin")) && Directory.Exists(Path.Combine(slice, "empty")),
            "manifest selection creates only the requested files and directories");
        string destA = Path.Combine(fixture.FullName, "store-a-copy");
        var restored = store.Materialize(idA, destA, new() { VerifyContents = true });
        Check(Directory.Exists(Path.Combine(destA, "empty")) && File.GetLastWriteTimeUtc(Path.Combine(destA, "a.txt")) == stamp,
            "Materialize recreates empty directories and preserves file mtimes");
        File.WriteAllText(Path.Combine(destA, "a.txt"), "mutated");
        Check(File.ReadAllText(Path.Combine(treeA.FullName, "a.txt")) == "a-only",
            "writing a materialized tree never pollutes the imported tree");
        if (restored.UsedBlockCloning)
        {
            store.Materialize(idB, Path.Combine(fixture.FullName, "second-copy"));
            var hot = store.Materialize(idA, Path.Combine(fixture.FullName, "after-rotation"));
            Check(hot.Rotations == 1 && hot.RotationBytes == shared.Length, "materialization rotates the shared hot blob");
        }
        using var retained = view.OpenRead("a.txt");
        store.Remove(idA);
        try { using var invalid = view.OpenRead("shared.bin"); throw new InvalidOperationException("Retired view accepted a new read"); }
        catch (FileNotFoundException) { }
        long collected = store.CollectGarbage();
        Check(retained.ReadByte() == 'a', "an already open reader survives retirement and GC");
        string destB = Path.Combine(fixture.FullName, "store-b-copy");
        store.Materialize(idB, destB);
        Check(collected == 1 && File.ReadAllText(Path.Combine(destB, "b.txt")) == "b-only" &&
              File.ReadAllBytes(Path.Combine(destB, "shared.bin")).AsSpan().SequenceEqual(shared),
            "GC drops only the removed manifest's private blob and keeps the deduplicated shared blob");

        var hash = store.OpenTree(idB).Manifest.GetEntry("b.txt")!.Sha256!;
        string corrupt = Path.Combine(fixture.FullName, "store-root", "objects", hash[..2], hash);
        File.WriteAllText(corrupt, "BAD!!!"); // Same length, different content.
        try { store.Verify(idB); throw new InvalidOperationException("Corruption was accepted"); }
        catch (InvalidDataException) { Check(true, "full store verification detects equal-length object corruption"); }
    }
}
