using System.ComponentModel;
using System.Globalization;
using FuFuReFS;

// E4: find the exact clone ordinal where a ReFS block-reference limit first forces a physical
// fallback, compare that with clones taken from an already-cloned file, confirm the Win32 347
// error under RequireBlockClone, and exercise RotatingCloneSource across its rotation threshold.
// The tool does not query undocumented extent reference counts; observed fallbacks and rotation
// events are the evidence.
internal static class E4ReferenceLimit
{
    public static int Run(Args args)
    {
        args.EnsureOnly("parent", "copies", "file-bytes", "verify-every", "rotate-after", "keep",
            "continue-after-fallback");
        string parent = args.Required("parent");
        int copies = args.Int("copies", 10_000);
        int bytes = args.Int("file-bytes", 65536);
        int verifyEvery = args.Int("verify-every", 1000);
        int rotateAfter = args.Int("rotate-after", 8000);
        if (copies is < 1 or > 100_000) throw new ArgumentOutOfRangeException(nameof(copies), "--copies must be between 1 and 100000.");
        if (bytes is < 8 or > 4 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(bytes), "--file-bytes must be between 8 and 4194304.");
        if (verifyEvery is < 0 or > 100_000) throw new ArgumentOutOfRangeException(nameof(verifyEvery));
        if (rotateAfter is < 1 or > 50_000) throw new ArgumentOutOfRangeException(nameof(rotateAfter), "--rotate-after must be between 1 and 50000.");
        bool keep = args.Flag("keep");
        bool continueAfterFallback = args.Flag("continue-after-fallback");

        using var root = new PlanRoot(parent, "e4", keep);
        var caps = ReFS.Probe(root.FullPath);
        if (!caps.SupportsBlockCloning)
            throw new NotSupportedException("E4 requires --parent on a ReFS volume: " + (caps.UnavailableReason ?? caps.FileSystem));
        if (bytes < caps.ClusterBytes)
            Console.Error.WriteLine($"WARNING: --file-bytes ({bytes}) is below the {caps.ClusterBytes}-byte cluster; clones will be physical and no block reference limit applies.");

        string files = root.Sub("files"), level1 = root.Sub("l1"), level2 = root.Sub("l2"), rotation = root.Sub("rotation");
        Directory.CreateDirectory(Path.Combine(root.FullPath, "rotation-state"));
        byte[] content = new byte[bytes];
        new Random(7).NextBytes(content);
        DateTime stamp = new(2025, 1, 1, 7, 0, 0, DateTimeKind.Utc);
        string NewBase(string name)
        {
            string path = Path.Combine(files, name);
            File.WriteAllBytes(path, content);
            File.SetLastWriteTimeUtc(path, stamp);
            return path;
        }

        Csv.Header("phase", "ordinal", "ms", "allocated", "clonedBytes", "copiedBytes", "fallbacks",
            "strictError", "rotated", "rotationBytes", "verified", "error");
        var options = new CloneOptions { MaxParallelism = 1 };
        int verifiedChecks = 0;

        int CloneSeries(string phase, string source, string directory, int limit, bool stopAtFallback)
        {
            int firstFallback = 0, attempted = 0;
            for (int ordinal = 1; ordinal <= limit; ordinal++)
            {
                attempted = ordinal;
                string destination = Path.Combine(directory, ordinal.ToString("D6", CultureInfo.InvariantCulture));
                CloneReport report = default;
                BenchTime timing = default;
                string error = "";
                try
                {
                    timing = Bench.Time(() => report = ReFS.CloneFile(source, destination, options));
                }
                catch (Exception e)
                {
                    error = e.GetType().Name + ": " + e.Message;
                }
                bool check = error.Length == 0 && verifyEvery > 0 &&
                    (ordinal % verifyEvery == 0 || report.ReferenceLimitFallbacks > 0);
                string verified = "";
                if (check)
                {
                    bool same = Trees.SameFile(source, destination);
                    verified = same ? "true" : "false";
                    verifiedChecks++;
                    if (!same) Console.Error.WriteLine($"{phase} #{ordinal}: content mismatch after clone");
                }
                Csv.Write(phase, ordinal, timing.Ms, timing.AllocatedBytes, report.ClonedBytes,
                    report.CopiedBytes, report.ReferenceLimitFallbacks, "", "", "", verified, error);
                if (error.Length > 0) break;
                if (report.ReferenceLimitFallbacks > 0)
                {
                    if (firstFallback == 0) firstFallback = ordinal;
                    if (stopAtFallback) break;
                }
            }
            Console.Error.WriteLine($"E4 {phase}: attempted {attempted}, first fallback {(firstFallback == 0 ? "not reached" : firstFallback.ToString(CultureInfo.InvariantCulture))}");
            return firstFallback;
        }

        // Level 1: every clone references the original file's extents.
        string base1 = NewBase("base1.bin");
        int level1First = CloneSeries("l1", base1, level1, copies, !continueAfterFallback);

        // Confirm that the strict mode reports exactly the documented Win32 error 347 and leaves no output.
        string probe = Path.Combine(files, "strict-probe.bin");
        string strictError = "not-attempted";
        if (level1First > 0)
        {
            try
            {
                ReFS.CloneFile(base1, probe, new CloneOptions { Mode = CloneMode.RequireBlockClone, MaxParallelism = 1 });
                strictError = "no-error";
            }
            catch (Win32Exception e)
            {
                strictError = "Win32=" + e.NativeErrorCode.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception e)
            {
                strictError = e.GetType().Name + ": " + e.Message;
            }
            string note = File.Exists(probe) ? "target-left-behind" : "target-absent";
            Csv.Write("l1-strict", level1First, "", "", "", "", "", strictError, "", "", "", note);
            try { File.Delete(probe); } catch (IOException) { }
            Console.Error.WriteLine($"E4 l1-strict: {strictError}, {note}");
        }
        else
        {
            Csv.Write("l1-strict", "", "", "", "", "", "", strictError, "", "", "", "limit not reached");
        }

        if (!keep)
        {
            try { ReFS.DeleteDirectory(level1); } catch (IOException e) { Console.Error.WriteLine("Cleanup l1 failed: " + e.Message); }
        }

        // Level 2: clone source is itself a clone. The same extents are referenced again.
        string base2 = NewBase("base2.bin");
        string level2Source = Path.Combine(files, "level2-source.bin");
        ReFS.CloneFile(base2, level2Source, options);
        int level2First = CloneSeries("l2", level2Source, level2, copies, !continueAfterFallback);
        if (!keep)
        {
            try { ReFS.DeleteDirectory(level2); } catch (IOException e) { Console.Error.WriteLine("Cleanup l2 failed: " + e.Message); }
        }

        // Rotation: a managed replica replaces the baseline before the threshold is crossed.
        string base3 = NewBase("base3.bin");
        string state = Path.Combine(root.FullPath, "rotation-state");
        var rotating = new RotatingCloneSource(base3, state, rotateAfter);
        int rotationCopies = Math.Min(rotateAfter + 3, 50_000);
        int rotations = 0, firstRotation = 0;
        Csv.Write("rotation-summary", 0, "", "", "", "", "", "", "", "", "",
            $"threshold={rotateAfter}; copies={rotationCopies}");
        for (int ordinal = 1; ordinal <= rotationCopies; ordinal++)
        {
            string destination = Path.Combine(rotation, ordinal.ToString("D6", CultureInfo.InvariantCulture));
            RotationReport? report = null;
            BenchTime timing = default;
            string error = "";
            try
            {
                timing = Bench.Time(() => report = rotating.CloneTo(destination));
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            bool rotated = report?.Rotated == true;
            if (rotated)
            {
                rotations++;
                if (firstRotation == 0) firstRotation = ordinal;
            }
            bool check = error.Length == 0 && (ordinal == 1 || rotated || ordinal == rotationCopies);
            string verified = check ? Trees.SameFile(base3, destination) ? "true" : "false" : "";
            Csv.Write("rotation", ordinal, timing.Ms, timing.AllocatedBytes,
                report?.CloneResult.ClonedBytes ?? 0, report?.CloneResult.CopiedBytes ?? 0,
                report?.CloneResult.ReferenceLimitFallbacks ?? 0, "", rotated,
                report?.RotationBytes ?? 0, verified, error);
            if (error.Length > 0)
            {
                Console.Error.WriteLine($"E4 rotation failed at {ordinal}: {error}");
                break;
            }
        }
        Console.Error.WriteLine($"E4 rotation: {rotations} rotation(s), first at {(firstRotation == 0 ? "none" : firstRotation.ToString(CultureInfo.InvariantCulture))}; verified checks {verifiedChecks}");
        if (!keep)
        {
            try { ReFS.DeleteDirectory(rotation); } catch (IOException e) { Console.Error.WriteLine("Cleanup rotation failed: " + e.Message); }
        }

        root.Completed = true;
        return 0;
    }
}
