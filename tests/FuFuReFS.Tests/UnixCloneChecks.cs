using FuFuReFS;

// Wire into tests/FuFuReFS.Tests/Program.cs without changing the portable assertions:
//   UnixCloneChecks.Run(tmp.CreateSubdirectory("unix-clone"));
// The checks exercise whichever path the current volume reports: native FICLONE/clonefile when
// ReFS.Probe says it is available, otherwise the documented Auto fallback and Require rejection.
internal static class UnixCloneChecks
{
    internal static void Run(DirectoryInfo fixture)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Console.WriteLine("PASS unix clone checks skipped (requires Linux or macOS)");
            return;
        }

        var caps = ReFS.Probe(fixture.FullName);
        Check(caps.ClusterBytes > 0, "unix probe reports a usable block size");
        Check(!string.IsNullOrEmpty(caps.FileSystem) && !string.IsNullOrEmpty(caps.VolumeId), "unix probe reports file system and volume identity");
        Check(caps.SupportsBlockCloning ? caps.UnavailableReason is null : caps.UnavailableReason is not null, "unix probe explains when native cloning is unavailable");
        var missing = ReFS.Probe(Path.Combine(fixture.FullName, "not-created"));
        Check(!missing.SupportsBlockCloning && missing.UnavailableReason is not null, "unix probe reports missing paths without throwing");

        var work = fixture.CreateSubdirectory("single");
        uint cluster = caps.ClusterBytes;
        int length = checked((int)Math.Max(cluster * 2 + 137L, 8192));
        var bytes = new byte[length];
        new Random(173).NextBytes(bytes);
        string source = Path.Combine(work.FullName, "source.bin");
        File.WriteAllBytes(source, bytes);
        var stamp = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, stamp);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(source, mode);
        bool native = caps.SupportsBlockCloning;

        string physical = Path.Combine(work.FullName, "physical.bin");
        var copy = ReFS.CloneFile(source, physical, new CloneOptions { Mode = CloneMode.PhysicalCopy });
        Check(copy.Files == 1 && copy.ClonedBytes == 0 && copy.CopiedBytes == bytes.Length && !copy.UsedBlockCloning &&
              copy.ReferenceLimitFallbacks == 0, "physical unix copy reports copied bytes");
        Check(File.ReadAllBytes(physical).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(physical) == stamp &&
              File.GetUnixFileMode(physical) == mode, "physical unix copy preserves bytes, mode and timestamp");

        string automatic = Path.Combine(work.FullName, "automatic.bin");
        var auto = ReFS.CloneFile(source, automatic);
        Check(auto.Files == 1 && auto.ClonedBytes + auto.CopiedBytes == bytes.Length && auto.UsedBlockCloning == native &&
              auto.ReferenceLimitFallbacks == 0 &&
              (native ? auto.ClonedBytes == bytes.Length && auto.CopiedBytes == 0 : auto.ClonedBytes == 0 && auto.CopiedBytes == bytes.Length),
            "Auto reports the actual native clone or physical fallback bytes");
        Check(File.ReadAllBytes(automatic).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(automatic) == stamp &&
              File.GetUnixFileMode(automatic) == mode, "Auto copy preserves bytes, mode and timestamp");

        string strict = Path.Combine(work.FullName, "strict.bin");
        if (native)
        {
            var required = ReFS.CloneFile(source, strict, new CloneOptions { Mode = CloneMode.RequireBlockClone, CollectTimings = true });
            Check(required.Files == 1 && required.UsedBlockCloning && required.ClonedBytes == bytes.Length &&
                  required.CopiedBytes == 0 && required.ReferenceLimitFallbacks == 0,
                "RequireBlockClone uses native CoW and reports the whole file as cloned");
            var timing = required.Timings ?? throw new InvalidOperationException("CollectTimings must populate CloneReport.Timings");
            Check(timing.Elapsed > TimeSpan.Zero, "native clone fills CloneReport.Timings");
            Check(File.ReadAllBytes(strict).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(strict) == stamp &&
                  File.GetUnixFileMode(strict) == mode, "native clone preserves bytes, mode and timestamp");
            using (var writer = new FileStream(strict, FileMode.Open, FileAccess.Write, FileShare.None))
                writer.WriteByte((byte)~bytes[0]);
            Check(File.ReadAllBytes(source).SequenceEqual(bytes), "writing a native clone leaves the source untouched");
            Check(File.ReadAllBytes(strict)[0] == (byte)~bytes[0], "native clone destination is independently writable");
        }
        else
        {
            try
            {
                ReFS.CloneFile(source, strict, new CloneOptions { Mode = CloneMode.RequireBlockClone });
                throw new InvalidOperationException("RequireBlockClone must reject a volume without native CoW.");
            }
            catch (NotSupportedException) { }
            Check(!File.Exists(strict), "rejected RequireBlockClone leaves no destination behind");
        }

        string readOnlySource = Path.Combine(work.FullName, "readonly.bin");
        File.WriteAllBytes(readOnlySource, bytes);
        File.SetLastWriteTimeUtc(readOnlySource, stamp);
        var readOnlyMode = UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        File.SetUnixFileMode(readOnlySource, readOnlyMode);
        string readOnlyDest = Path.Combine(work.FullName, "readonly-copy.bin");
        var readOnly = ReFS.CloneFile(readOnlySource, readOnlyDest,
            new CloneOptions { Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto });
        Check(readOnly.Files == 1 && readOnly.ClonedBytes + readOnly.CopiedBytes == bytes.Length, "a read-only source clones to a new file");
        Check(File.ReadAllBytes(readOnlyDest).SequenceEqual(bytes) && File.GetUnixFileMode(readOnlyDest) == readOnlyMode &&
              File.GetLastWriteTimeUtc(readOnlyDest) == stamp, "read-only mode and timestamp survive the native or fallback path");

        string emptySource = Path.Combine(work.FullName, "empty.bin");
        File.WriteAllBytes(emptySource, []);
        File.SetLastWriteTimeUtc(emptySource, stamp);
        File.SetUnixFileMode(emptySource, mode);
        string emptyDest = Path.Combine(work.FullName, "empty-copy.bin");
        var empty = ReFS.CloneFile(emptySource, emptyDest,
            new CloneOptions { Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto });
        Check(empty.Files == 1 && empty.ClonedBytes == 0 && empty.CopiedBytes == 0 && new FileInfo(emptyDest).Length == 0,
            "an empty file reports no cloned or copied bytes");
        Check(File.GetUnixFileMode(emptyDest) == mode && File.GetLastWriteTimeUtc(emptyDest) == stamp,
            "an empty copy preserves mode and timestamp");

        if (cluster > 1)
        {
            var smallBytes = new byte[Math.Min(512, checked((int)cluster - 1))];
            new Random(19).NextBytes(smallBytes);
            string smallSource = Path.Combine(work.FullName, "small.bin");
            File.WriteAllBytes(smallSource, smallBytes);
            File.SetLastWriteTimeUtc(smallSource, stamp);
            File.SetUnixFileMode(smallSource, mode);
            string smallDest = Path.Combine(work.FullName, "small-copy.bin");
            var small = ReFS.CloneFile(smallSource, smallDest,
                new CloneOptions { Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto });
            Check(small.Files == 1 && small.ClonedBytes == 0 && small.CopiedBytes == smallBytes.Length &&
                  !small.UsedBlockCloning, "files smaller than a block are physically copied and reported as copied");
            Check(File.ReadAllBytes(smallDest).SequenceEqual(smallBytes) && File.GetUnixFileMode(smallDest) == mode,
                "sub-block copy preserves bytes and mode");
        }

        string thresholdDest = Path.Combine(work.FullName, "threshold.bin");
        var threshold = ReFS.CloneFile(source, thresholdDest, new CloneOptions
        {
            Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto,
            SmallFileBytes = bytes.Length + 1
        });
        Check(threshold.Files == 1 && threshold.ClonedBytes == 0 && threshold.CopiedBytes == bytes.Length,
            "SmallFileBytes above the source length forces a physical copy");

        string ephemeral = Path.Combine(work.FullName, "ephemeral.bin");
        ReFS.CloneFile(source, ephemeral, new CloneOptions
        {
            Mode = native ? CloneMode.RequireBlockClone : CloneMode.Auto,
            PreserveTimestamps = false
        });
        Check(File.GetLastWriteTimeUtc(ephemeral) != stamp, "PreserveTimestamps=false does not restore the source timestamp");

        string existing = Path.Combine(work.FullName, "existing.bin");
        File.WriteAllText(existing, "keep");
        try
        {
            ReFS.CloneFile(source, existing);
            throw new InvalidOperationException("An existing destination must fail.");
        }
        catch (IOException) { }
        Check(File.ReadAllText(existing) == "keep", "an existing destination stays untouched");
        Console.WriteLine($"PASS unix clone checks native={native} fs={caps.FileSystem} block={cluster}");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
}
