using System.Globalization;
using FuFuReFS;

// E5: create ten workspace copies on the ReFS volume (block-cloned) and ten physical copies on a
// second volume, then compare logical bytes with the free-space delta measured around each copy.
// Free space is a noisy but honest measure of actual volume occupancy; a control row measures the
// background drift before the copies start. This tool does not inspect backup software.
internal static class E5Footprint
{
    public static int Run(Args args)
    {
        args.EnsureOnly("parent", "target", "source", "files", "bytes", "copies", "verify-sample", "keep");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("E5 requires Windows and a ReFS source volume.");
        string parent = Path.GetFullPath(args.Required("parent"));
        string target = Path.GetFullPath(args.Required("target"));
        int files = args.Int("files", 2000);
        int bytesPerFile = args.Int("bytes", 8192);
        int copies = args.Int("copies", 10);
        int verifySample = args.Int("verify-sample", 32);
        if (files is < 1 or > 200_000) throw new ArgumentOutOfRangeException(nameof(files), "--files must be between 1 and 200000.");
        if (bytesPerFile is < 1 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(bytesPerFile), "--bytes must be between 1 and 1048576.");
        if (copies is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(copies), "--copies must be between 1 and 100.");
        if (verifySample < 0) throw new ArgumentOutOfRangeException(nameof(verifySample));
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("--parent not found: " + parent);
        if (!Directory.Exists(target)) throw new DirectoryNotFoundException("--target not found: " + target);
        string? targetRootPath = Path.GetPathRoot(target);
        if (targetRootPath is null || targetRootPath.Length != 3)
            throw new ArgumentException("--target must be a local drive path such as D:\\scratch.");
        var targetDrive = new DriveInfo(targetRootPath);
        if (!targetDrive.IsReady) throw new IOException("Target volume is not ready: " + targetRootPath);
        if (targetDrive.DriveType != DriveType.Fixed)
            throw new ArgumentException("--target must be a fixed local volume; found " + targetDrive.DriveType + ".");
        bool keep = args.Flag("keep");

        using var refsRoot = new PlanRoot(parent, "e5", keep);
        var caps = ReFS.Probe(refsRoot.FullPath);
        if (!caps.SupportsBlockCloning)
            throw new NotSupportedException("E5 requires --parent on a ReFS volume: " + (caps.UnavailableReason ?? caps.FileSystem));
        string refsVolume = Path.GetPathRoot(refsRoot.FullPath)!;
        if (string.Equals(refsVolume, targetRootPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--target must be on a different volume than --parent.");
        using var targetRoot = new PlanRoot(target, "e5-target", keep);
        var sourceDrive = new DriveInfo(refsVolume);
        if (!sourceDrive.IsReady) throw new IOException("Source volume is not ready: " + refsVolume);

        Csv.Header("volume", "format", "stage", "index", "files", "dirs", "logicalBytes",
            "freeBefore", "freeAfter", "usedBytes", "ms", "clonedBytes", "copiedBytes", "fallbacks",
            "verifyMismatches", "error");

        void Control(DriveInfo drive, string stage)
        {
            long before = drive.AvailableFreeSpace;
            Thread.Sleep(250);
            long after = drive.AvailableFreeSpace;
            Csv.Write(drive.Name, drive.DriveFormat, stage, "", "", "", "", before, after, before - after,
                250, "", "", "", "", "");
        }

        void Emit(DriveInfo drive, string stage, int index, TreeStats stats, long before, long after,
            BenchTime timing, CloneReport report, int mismatches, string error)
        {
            Csv.Write(drive.Name, drive.DriveFormat, stage, index.ToString(CultureInfo.InvariantCulture),
                stats.Files, stats.Directories, stats.Bytes, before, after, before - after, timing.Ms,
                report.ClonedBytes, report.CopiedBytes, report.ReferenceLimitFallbacks,
                mismatches < 0 ? "" : mismatches.ToString(CultureInfo.InvariantCulture), error);
        }

        string staged;
        string? source = args.Get("source");
        if (source is { Length: > 0 })
        {
            source = Path.GetFullPath(source);
            if (!Directory.Exists(source)) throw new DirectoryNotFoundException("--source not found: " + source);
            staged = Path.Combine(refsRoot.FullPath, "source");
            CloneReport copy = default;
            BenchTime staging = Bench.Time(() => copy = ReFS.CloneDirectory(source, staged,
                new CloneOptions { Mode = CloneMode.Auto }));
            TreeStats sourceStats = Trees.Count(staged);
            Console.Error.WriteLine($"E5: staged source {source}: files={sourceStats.Files} dirs={sourceStats.Directories} " +
                $"bytes={sourceStats.Bytes} cloned={copy.ClonedBytes} copied={copy.CopiedBytes}");
            Csv.Write(refsVolume, sourceDrive.DriveFormat, "source-copy", 0, sourceStats.Files,
                sourceStats.Directories, sourceStats.Bytes, "", "", "", staging.Ms,
                copy.ClonedBytes, copy.CopiedBytes, copy.ReferenceLimitFallbacks, "", "");
        }
        else
        {
            staged = refsRoot.Sub("source");
            Generate(staged, files, bytesPerFile);
        }

        TreeStats stats = Trees.Count(staged);
        string[] sample = Trees.Sample(staged, verifySample);
        Console.Error.WriteLine($"E5: workspaces={copies} files={stats.Files} dirs={stats.Directories} logicalBytes={stats.Bytes}");

        long required = stats.Bytes * copies + 128L * 1024 * 1024;
        if (targetDrive.AvailableFreeSpace < required)
            throw new IOException($"Target volume has {targetDrive.AvailableFreeSpace} bytes free; at least {required} are needed.");
        if (sourceDrive.AvailableFreeSpace < 64L * 1024 * 1024)
            throw new IOException("The ReFS volume has less than 64 MiB free.");

        Control(sourceDrive, "control");
        Control(targetDrive, "control");

        string refsCopies = refsRoot.Sub("copies");
        string targetCopies = targetRoot.Sub("copies");
        long refsLogical = 0, refsUsed = 0, targetLogical = 0, targetUsed = 0;
        var cloneOptions = new CloneOptions { Mode = CloneMode.RequireBlockClone, CollectTimings = true };
        var physicalOptions = new CloneOptions { Mode = CloneMode.PhysicalCopy, CollectTimings = true };

        for (int index = 1; index <= copies; index++)
        {
            string destination = Path.Combine(refsCopies, index.ToString("D2", CultureInfo.InvariantCulture));
            string targetDestination = Path.Combine(targetCopies, index.ToString("D2", CultureInfo.InvariantCulture));
            long before = sourceDrive.AvailableFreeSpace;
            CloneReport report = default;
            BenchTime timing = default;
            string error = "";
            try
            {
                timing = Bench.Time(() => report = ReFS.CloneDirectory(staged, destination, cloneOptions));
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            long after = sourceDrive.AvailableFreeSpace;
            int mismatches = error.Length == 0 && sample.Length > 0 ? Trees.CompareContent(staged, destination, sample) : -1;
            Emit(sourceDrive, "refs-clone", index, stats, before, after, timing, report, mismatches, error);
            refsLogical += stats.Bytes;
            refsUsed += before - after;
            if (error.Length > 0) Console.Error.WriteLine($"E5 refs copy {index} failed: {error}");

            long targetBefore = targetDrive.AvailableFreeSpace;
            report = default;
            timing = default;
            error = "";
            try
            {
                timing = Bench.Time(() => report = ReFS.CloneDirectory(staged, targetDestination, physicalOptions));
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            long targetAfter = targetDrive.AvailableFreeSpace;
            mismatches = error.Length == 0 && sample.Length > 0 ? Trees.CompareContent(staged, targetDestination, sample) : -1;
            Emit(targetDrive, "physical-copy", index, stats, targetBefore, targetAfter, timing, report, mismatches, error);
            targetLogical += stats.Bytes;
            targetUsed += targetBefore - targetAfter;
            if (error.Length > 0) Console.Error.WriteLine($"E5 target copy {index} failed: {error}");
        }

        Console.Error.WriteLine($"E5 refs: logical={refsLogical} usedDelta={refsUsed} ratio={(refsLogical == 0 ? 0 : (double)refsUsed / refsLogical):F6}");
        Console.Error.WriteLine($"E5 target: logical={targetLogical} usedDelta={targetUsed} ratio={(targetLogical == 0 ? 0 : (double)targetUsed / targetLogical):F6}");
        refsRoot.Completed = true;
        targetRoot.Completed = true;
        return 0;
    }

    private static void Generate(string root, int files, int bytesPerFile)
    {
        const int width = 100;
        Directory.CreateDirectory(root);
        byte[] payload = new byte[bytesPerFile];
        new Random(1234).NextBytes(payload);
        DateTime stamp = new(2025, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < files; i++)
        {
            int directory = i / width;
            string path = Path.Combine(root, directory.ToString("D4", CultureInfo.InvariantCulture),
                (i % width).ToString("D4", CultureInfo.InvariantCulture));
            if (i % width == 0) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, payload);
            File.SetLastWriteTimeUtc(path, stamp);
        }
    }
}
