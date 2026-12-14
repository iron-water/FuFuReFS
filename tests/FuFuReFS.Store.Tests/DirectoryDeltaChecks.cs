using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Directory-delta regression checks restricted to the SnapshotStore surface: Initialize, Attach,
/// Workspace.Checkpoint, Workspace.InspectChanges, SnapshotStore.Manifest and SnapshotStore.OpenRead.
/// Every mkdir, rmdir, rename, cross-parent move and same-name recreation must be selected by the change journal
/// on ReFS (Checkpoint.Incremental), while any other volume may fall back to a full scan as long as the resulting
/// generation still describes the real bytes. The caller owns and deletes <c>root</c>, which must not exist yet.
/// </summary>
internal static class DirectoryDeltaChecks
{
    public static void Run(string root, bool refs)
    {
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A temporary root is required.", nameof(root));
        string basis = Directory.CreateDirectory(root).FullName;
        string source = Directory.CreateDirectory(Path.Combine(basis, "source")).FullName;
        Populate(source);
        string work = Directory.CreateDirectory(Path.Combine(basis, "work")).FullName;
        Populate(work);

        var store = SnapshotStore.Open(Path.Combine(basis, "store"));
        var seed = store.Initialize("main", source);
        Check(store.Head("main") == seed, "initialize points the branch at the first generation");
        ExpectFile(seed, "keep.txt", "keep-0");
        ExpectFile(seed, Path.Combine("tree", "leaf.txt"), "leaf-0");

        // Attach adopts the existing directory, so one checkpoint may still be the initial identity scan.
        using var ws = store.Attach("main", work);
        Check(Path.GetFullPath(ws.Root) == Path.GetFullPath(work), "attach keeps the existing directory");
        Check(ws.Base == seed && ws.Current == seed, "attach starts at the branch head");
        var baseline = ws.Checkpoint();
        Print("baseline", baseline);
        Check(ws.Current == baseline.Id, "the baseline checkpoint advances the workspace");
        ExpectFile(baseline.Id, "keep.txt", "keep-0");
        ExpectFile(baseline.Id, Path.Combine("left", "only.txt"), "only-0");

        // mkdir: a new empty directory must reach the next generation.
        Directory.CreateDirectory(Path.Combine(work, "fresh"));
        var made = Step("mkdir", "fresh");
        ExpectDirectory(made.Id, "fresh");
        ExpectFile(made.Id, "keep.txt", "keep-0");

        // rmdir: the directory and its child disappear together.
        Directory.Delete(Path.Combine(work, "tree"), recursive: true);
        var pruned = Step("rmdir", "tree");
        ExpectGone(pruned.Id, "tree");
        ExpectGone(pruned.Id, Path.Combine("tree", "leaf.txt"));

        // Rename inside one directory keeps the bytes and drops the old name.
        File.Move(Path.Combine(work, "keep.txt"), Path.Combine(work, "kept.txt"));
        var renamed = Step("rename", "kept.txt");
        ExpectFile(renamed.Id, "kept.txt", "keep-0");
        ExpectGone(renamed.Id, "keep.txt");

        // Cross-parent move: both parents are rechecked and the child keeps its bytes.
        File.Move(Path.Combine(work, "left", "only.txt"), Path.Combine(work, "right", "only.txt"));
        var moved = Step("cross-parent move", Path.Combine("right", "only.txt"));
        ExpectFile(moved.Id, Path.Combine("right", "only.txt"), "only-0");
        ExpectGone(moved.Id, Path.Combine("left", "only.txt"));

        // Same-name recreation: a new identity with different bytes under the old name.
        File.Delete(Path.Combine(work, "reborn.txt"));
        File.WriteAllText(Path.Combine(work, "reborn.txt"), "two");
        var reborn = Step("same-name recreation", "reborn.txt");
        ExpectFile(reborn.Id, "reborn.txt", "two");

        // A plain file deletion is the simplest namespace change of all.
        File.Delete(Path.Combine(work, "gone.txt"));
        var dropped = Step("delete a file", "gone.txt");
        ExpectGone(dropped.Id, "gone.txt");

        // The journal is fully consumed: nothing stays pending and an idle checkpoint still avoids a rescan.
        Check(ws.InspectChanges().Changes.Count == 0, "no change is pending after the last checkpoint");
        var idle = ws.Checkpoint();
        Print("idle", idle);
        Check(idle.ChangedPaths == 0, "an idle checkpoint records no change");
        if (refs) Check(idle.Incremental, "an idle checkpoint stays journal-incremental" + Reason(idle));
        ExpectFile(idle.Id, "kept.txt", "keep-0");
        ExpectFile(idle.Id, Path.Combine("right", "only.txt"), "only-0");
        ExpectFile(idle.Id, "reborn.txt", "two");
        Check(store.Head("main") == seed, "workspace checkpoints stay local to the branch head");

        // Every step above is verified through the same manifest and byte reads used by a restore.
        Checkpoint Step(string label, string changed)
        {
            var preview = ws.InspectChanges();
            Check(preview.From == ws.Current, "the preview starts at the current generation (" + label + ")");
            Check(preview.Changes.Any(change => SameRelative(change.RelativePath, changed)),
                "the preview names " + changed + " (" + label + ")");
            Check(ws.Current == preview.From, "the preview does not advance the workspace (" + label + ")");
            var before = ws.Current;
            var checkpoint = ws.Checkpoint();
            Console.WriteLine("INFO " + label + ": preview=" + preview.Changes.Count + "/incremental=" + preview.Incremental +
                " changed=" + checkpoint.ChangedPaths + " records=" + checkpoint.JournalRecords +
                " incremental=" + checkpoint.Incremental + " fallback=" + (checkpoint.FallbackReason ?? "none"));
            Check(checkpoint.Id != before && ws.Current == checkpoint.Id, "the checkpoint advances the workspace (" + label + ")");
            Check(checkpoint.ChangedPaths > 0, "the checkpoint records the change (" + label + ")");
            if (refs) Check(checkpoint.Incremental, "checkpoint after " + label + " is journal-incremental" + Reason(checkpoint));
            return checkpoint;
        }

        void Print(string label, Checkpoint checkpoint) =>
            Console.WriteLine("INFO " + label + ": changed=" + checkpoint.ChangedPaths + " records=" + checkpoint.JournalRecords +
                " incremental=" + checkpoint.Incremental + " fallback=" + (checkpoint.FallbackReason ?? "none"));

        void ExpectFile(GenerationId id, string path, string text)
        {
            var entry = store.Manifest(id).GetEntry(path);
            Check(entry is { Kind: EntryKind.File } recorded && recorded.Length == text.Length && ReadText(id, path) == text,
                "the generation stores " + path + " with the expected bytes");
        }

        void ExpectDirectory(GenerationId id, string path) =>
            Check(store.Manifest(id).GetEntry(path) is { Kind: EntryKind.Directory }, "the generation stores directory " + path);

        void ExpectGone(GenerationId id, string path) =>
            Check(store.Manifest(id).GetEntry(path) is null, "the generation drops " + path);

        string ReadText(GenerationId id, string path)
        {
            using var stream = store.OpenRead(id, path);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        static bool SameRelative(string left, string right) =>
            string.Equals(left.Replace('\\', '/'), right.Replace('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string Reason(Checkpoint checkpoint) =>
        checkpoint.FallbackReason is { } why ? " (fallback: " + why + ")" : "";

    // The attached workspace starts as an exact copy of the initialized source tree.
    private static void Populate(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "left"));
        Directory.CreateDirectory(Path.Combine(directory, "right"));
        Directory.CreateDirectory(Path.Combine(directory, "tree"));
        File.WriteAllText(Path.Combine(directory, "keep.txt"), "keep-0");
        File.WriteAllText(Path.Combine(directory, "gone.txt"), "gone-0");
        File.WriteAllText(Path.Combine(directory, "reborn.txt"), "one");
        File.WriteAllText(Path.Combine(directory, "left", "only.txt"), "only-0");
        File.WriteAllText(Path.Combine(directory, "tree", "leaf.txt"), "leaf-0");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("DirectoryDeltaChecks: " + label);
        Console.WriteLine("PASS " + label);
    }
}
