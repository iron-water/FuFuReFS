using FuFuReFS.Store;

internal static class ForkMetadataChecks
{
    internal static void Run(string root, bool native)
    {
        if (!OperatingSystem.IsWindows()) return;
        string source = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        string target = Path.Combine(root, "work");
        FileAttributes[] flags = [FileAttributes.Normal, FileAttributes.Archive, FileAttributes.Hidden,
            FileAttributes.ReadOnly | FileAttributes.System, FileAttributes.ReadOnly | FileAttributes.Archive];
        var stamp = new DateTime(2023, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        foreach (var flag in flags)
        foreach (int size in new[] { 0, 7, 4096, 8193 })
        {
            string file = Path.Combine(source, $"{(int)flag}-{size}");
            File.WriteAllBytes(file, new byte[size]);
            File.SetLastWriteTimeUtc(file, stamp);
            File.SetAttributes(file, flag);
        }
        var s = SnapshotStore.Open(Path.Combine(root, "store"));
        var seed = s.Initialize("main", source);
        using var ws = s.Fork(seed, target);
        foreach (string original in Directory.EnumerateFiles(source))
        {
            var dest = Path.Combine(target, Path.GetFileName(original));
            if (File.GetAttributes(dest) != File.GetAttributes(original) || File.GetLastWriteTimeUtc(dest) != stamp ||
                !File.ReadAllBytes(dest).SequenceEqual(File.ReadAllBytes(original)))
                throw new IOException($"Fork metadata mismatch {dest}: {File.GetAttributes(original)} -> {File.GetAttributes(dest)}");
        }
        var first = ws.Checkpoint();
        if (first.ChangedPaths != 0 || native && !first.Incremental) throw new IOException("Metadata fork lost its baseline");
        ws.Destroy();
        Console.WriteLine("PASS fork restores attributes and times on empty, small, aligned and tail files");
    }
}
