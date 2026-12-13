using FuFuReFS;

// Long-lived tracker over a burst of small mutations, then cancellation and recovery.
internal static partial class FeatureChecks
{
    internal static void Scale(DirectoryInfo fixture, bool native)
    {
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
        static void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name);
        }
        // Byte-for-byte comparison of every file plus the exact directory set.
        static bool SameTree(string a, string b)
        {
            static string[] Names(string root, bool files) => (files
                    ? Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                    : Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
                .Select(p => Path.GetRelativePath(root, p)).Order().ToArray();
            var srcFiles = Names(a, true);
            return srcFiles.SequenceEqual(Names(b, true), StringComparer.OrdinalIgnoreCase) &&
                Names(a, false).SequenceEqual(Names(b, false), StringComparer.OrdinalIgnoreCase) &&
                srcFiles.All(p => File.ReadAllBytes(Path.Combine(a, p)).SequenceEqual(File.ReadAllBytes(Path.Combine(b, p))));
        }

        var root = fixture.CreateSubdirectory("scale-src");
        var shared = Directory.CreateDirectory(Path.Combine(root.FullName, "shared"));
        var deep = Directory.CreateDirectory(Path.Combine(root.FullName, "nested", "deep"));
        var doomed = Directory.CreateDirectory(Path.Combine(root.FullName, "doomed", "inner"));
        var stamp = new DateTime(2025, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        string one = Path.Combine(shared.FullName, "one.bin"), two = Path.Combine(shared.FullName, "two.bin");
        File.WriteAllBytes(one, [.. Enumerable.Range(0, 200).Select(i => (byte)i)]);
        File.WriteAllBytes(two, new byte[201]);
        File.WriteAllText(Path.Combine(deep.FullName, "deep.txt"), "deep");
        File.WriteAllText(Path.Combine(root.FullName, "old.txt"), "OLD!");
        File.WriteAllText(Path.Combine(doomed.FullName, "x.txt"), "x");
        File.SetLastWriteTimeUtc(one, stamp);
        File.SetLastWriteTimeUtc(two, stamp);

        string mirror = Path.Combine(fixture.FullName, "scale-dst");
        var tracker = new SyncTracker { UseJournalNames = native };
        var options = new CloneOptions { Tracker = tracker };
        SyncReport Sync(string label)
        {
            var report = ReFS.SyncDirectory(root.FullName, mirror, options);
            string tracking = report.Tracking is { } t
                ? $"incremental={t.Incremental} records={t.JournalRecords} fallback={t.FallbackReason ?? "none"}" : "unreported";
            Console.WriteLine($"INFO scale {label} ({(native ? "native" : "non-native")}): files={report.Files} unchanged={report.UnchangedFiles} {tracking}");
            return report;
        }

        var baseline = Sync("baseline");
        Check(baseline.Tracking is not null && baseline.Files == 5 && SameTree(root.FullName, mirror),
            "tracked sync establishes the mirror, its index and the verified baseline");
        var steady = Sync("no change");
        Check(steady.Files == 0 && steady.CopiedBytes == 0 && SameTree(root.FullName, mirror),
            "a second sync over an unchanged source copies nothing");

        // Equal length and a restored timestamp: only verification can see this rewrite.
        File.WriteAllBytes(one, Enumerable.Repeat((byte)9, 200).ToArray());
        File.SetLastWriteTimeUtc(one, stamp);
        var rewrite = Sync("source rewrite");
        if (rewrite.Tracking is { Incremental: true, ParentRescans: 0 } targeted)
            Check(targeted.TargetedFiles == 1 && rewrite.UnchangedFiles == 0, "a known USN identity skips the unchanged sibling");
        Check(File.ReadAllBytes(Path.Combine(mirror, "shared", "one.bin")).SequenceEqual(File.ReadAllBytes(one)),
            "a same-length same-timestamp source rewrite still reaches the mirror");

        // The mirror changed behind our back before the sync, again with the trusted size and timestamp.
        string tampered = Path.Combine(mirror, "shared", "two.bin");
        File.WriteAllBytes(tampered, Enumerable.Repeat((byte)7, 201).ToArray());
        File.SetLastWriteTimeUtc(tampered, stamp);
        Sync("destination rewrite");
        Check(File.ReadAllBytes(tampered).SequenceEqual(File.ReadAllBytes(two)),
            "an independently rewritten mirror file is repaired");

        // Three changes under one parent, handled by a single synchronize call.
        File.WriteAllText(Path.Combine(shared.FullName, "one.bin"), "one-v2");
        File.WriteAllText(Path.Combine(shared.FullName, "two.bin"), "two-v2!");
        File.WriteAllText(Path.Combine(shared.FullName, "fresh.txt"), "fresh");
        var batch = Sync("same-parent batch");
        Check(batch.Files == 3 && SameTree(root.FullName, mirror),
            "multiple sibling changes land together without cross-talk");

        File.Move(Path.Combine(root.FullName, "old.txt"), Path.Combine(root.FullName, "new.txt"));
        File.WriteAllText(Path.Combine(root.FullName, "old.txt"), "REUSE");
        Sync("rename and reuse");
        Check(File.ReadAllText(Path.Combine(mirror, "new.txt")) == "OLD!" && File.ReadAllText(Path.Combine(mirror, "old.txt")) == "REUSE",
            "a rename followed by a new file under the old name mirrors both");

        var moved = Path.Combine(deep.FullName, "moved.txt");
        File.Move(Path.Combine(root.FullName, "new.txt"), moved);
        Sync("move to another parent");
        File.WriteAllText(moved, "NEXT");
        Sync("rewrite after move");
        Check(SameTree(root.FullName, mirror), "a relocated file ID stays bound to its new parent");

        Directory.Move(doomed.Parent!.FullName, Path.Combine(root.FullName, "raised"));
        Sync("directory move");
        Check(Directory.Exists(Path.Combine(mirror, "raised", "inner")) && !Directory.Exists(Path.Combine(mirror, "doomed")),
            "moving a whole directory relocates it and leaves no stale subtree");

        // Cancellation keeps the mirror and the tracker usable for the next run.
        File.WriteAllText(Path.Combine(deep.FullName, "after.txt"), "after");
        Reject<OperationCanceledException>(() => ReFS.SyncDirectory(root.FullName, mirror, options, new CancellationToken(true)));
        Check(!File.Exists(Path.Combine(mirror, "nested", "deep", "after.txt")), "a cancelled sync writes nothing");
        var recovered = Sync("recovery after cancel");
        Check(recovered.Tracking is not null && SameTree(root.FullName, mirror),
            "the sync after cancellation recovers a byte-identical mirror");

        // Exercise parent validation above the parallel threshold, with writers on both sides.
        string[] paths = Enumerable.Range(0, 16).Select(i => Path.Combine("batch", $"part{i}", "value")).ToArray();
        foreach (string p in paths)
        {
            string file = Path.Combine(root.FullName, p);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "before");
            File.SetLastWriteTimeUtc(file, stamp);
        }
        Sync("batch baseline");
        foreach (int workers in new[] { 1, 4 })
        {
            for (int i = 0; i < paths.Length; i++)
            {
                string file = Path.Combine(i % 2 == 0 ? root.FullName : mirror, paths[i]);
                File.WriteAllText(file, workers == 1 ? "change" : "second");
                File.SetLastWriteTimeUtc(file, stamp);
            }
            var fixedBatch = ReFS.SyncDirectory(root.FullName, mirror, options with { MaxParallelism = workers });
            Check(fixedBatch.Files == paths.Length && SameTree(root.FullName, mirror),
                $"{workers} workers repair same-time edits across multiple parents");
        }
    }
}
