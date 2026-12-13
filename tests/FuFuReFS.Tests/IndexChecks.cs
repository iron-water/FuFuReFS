using FuFuReFS;

// Manifest round-trips, content-sensitive comparison and incremental SyncTracker reporting.
internal static partial class FeatureChecks
{
    internal static void Manifest(DirectoryInfo fixture)
    {
        // Local so this partial class never collides with sibling check files.
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
        static byte[] Save(TreeManifest manifest)
        {
            using var buffer = new MemoryStream();
            manifest.Save(buffer);
            return buffer.ToArray();
        }
        var root = fixture.CreateSubdirectory("manifest-src");
        var stamp = new DateTime(2025, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        string probe = Path.Combine(root.FullName, "same.txt");
        File.WriteAllText(probe, "AAAA");
        File.SetLastWriteTimeUtc(probe, stamp);
        File.WriteAllBytes(Path.Combine(root.FullName, "zero.bin"), []);
        Directory.CreateDirectory(Path.Combine(root.FullName, "nested"));
        File.WriteAllText(Path.Combine(root.FullName, "nested", "child.txt"), "child");
        Directory.CreateDirectory(Path.Combine(root.FullName, "empty"));
        var capture = ReFS.CaptureManifest(root.FullName, hashContents: true);
        var roundOne = TreeManifest.Load(new MemoryStream(Save(capture)));
        var roundTwo = TreeManifest.Load(new MemoryStream(Save(ReFS.CaptureManifest(root.FullName, hashContents: true))));
        Check(roundOne.Compare(roundTwo).Count == 0 && roundOne.Compare(capture).Count == 0, "two saved manifests reload to the captured tree");
        Check(roundOne.CompareDirectory(root.FullName).Count == 0, "a reloaded manifest matches the untouched directory");
        // Same length plus a restored timestamp: only content hashing can see this rewrite.
        File.WriteAllText(probe, "BBBB");
        File.SetLastWriteTimeUtc(probe, stamp);
        Check(roundOne.CompareDirectory(root.FullName).Count == 1, "hashContents flags an equal-length equal-mtime rewrite");
        Directory.CreateDirectory(Path.Combine(root.FullName, "empty", "later"));
        Check(ReFS.CaptureManifest(root.FullName, hashContents: true).Compare(roundOne).Count == 2, "one new empty directory adds exactly one change");
    }

    internal static void Tracked(DirectoryInfo fixture, bool native)
    {
        static void Check(bool result, string label)
        {
            if (!result) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
        var root = fixture.CreateSubdirectory("track-src");
        var left = root.CreateSubdirectory("left");
        root.CreateSubdirectory("right");
        var stamp = new DateTime(2025, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        string stable = Path.Combine(root.FullName, "stable.txt");
        File.WriteAllText(stable, "AAAA");
        File.SetLastWriteTimeUtc(stable, stamp);
        string movable = Path.Combine(left.FullName, "movable.txt");
        File.WriteAllText(movable, "MOVE");
        File.SetLastWriteTimeUtc(movable, stamp);
        string mirror = Path.Combine(fixture.FullName, "track-dst");
        var tracker = new SyncTracker();
        var options = new CloneOptions { Tracker = tracker };
        // Fallback is always acceptable here: every step prints what the tracker chose and why.
        void Track(string label, SyncReport report)
        {
            var tracking = report.Tracking;
            bool? incremental = tracking?.Incremental;
            string reason = tracking?.FallbackReason ?? "none";
            Console.WriteLine($"INFO {label} ({(native ? "native" : "non-native")}): files={report.Files} unchanged={report.UnchangedFiles} " +
                $"deleted={report.DeletedFiles}/{report.DeletedDirectories} incremental={incremental?.ToString() ?? "unreported"} fallback={reason}");
            if (incremental == false && reason == "none") Console.WriteLine("WARN " + label + " fell back without a reason");
        }
        Track("first sync", ReFS.SyncDirectory(root.FullName, mirror, options));
        Check(File.ReadAllText(Path.Combine(mirror, "stable.txt")) == "AAAA" &&
              File.ReadAllText(Path.Combine(mirror, "left", "movable.txt")) == "MOVE", "a tracked sync still creates the whole destination tree");
        // Destination rewritten behind our back with the size and timestamp the fast path trusts.
        string tampered = Path.Combine(mirror, "stable.txt");
        File.WriteAllText(tampered, "BBBB");
        File.SetLastWriteTimeUtc(tampered, stamp);
        Track("destination rewritten", ReFS.SyncDirectory(root.FullName, mirror, options));
        Check(File.ReadAllText(tampered) == "AAAA", "tracked mirror repairs a same-mtime destination edit even on fallback");
        File.Move(Path.Combine(left.FullName, "movable.txt"), Path.Combine(root.FullName, "right", "movable.txt"));
        Track("source move", ReFS.SyncDirectory(root.FullName, mirror, options));
        Check(File.ReadAllText(Path.Combine(mirror, "right", "movable.txt")) == "MOVE" && !File.Exists(Path.Combine(mirror, "left", "movable.txt")),
            "a tracked sync follows a move between two existing source directories");
        File.WriteAllText(Path.Combine(mirror, "stray.txt"), "stray");
        Track("destination extra file", ReFS.SyncDirectory(root.FullName, mirror, options));
        Check(!File.Exists(Path.Combine(mirror, "stray.txt")), "a tracked sync drops a destination-only file");
        tracker.Reset();
        var reset = ReFS.SyncDirectory(root.FullName, mirror, options);
        Check(reset.Tracking is { Incremental: false, FallbackReason: not null }, "reset tracker rebuilds verified state");
    }
}
