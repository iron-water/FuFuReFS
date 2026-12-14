using System.Globalization;
using FuFuReFS;

// E2: clone cost for real repositories, optional worktree and robocopy comparisons, a
// SmallFileBytes/parallelism matrix, and a least-squares per-file cost fit. Source repositories
// are never written to. Worktree runs are made against a private ReFS copy so that the original
// repository's .git/worktrees directory is not modified.
internal static class E2Clone
{
    public static int Run(Args args)
    {
        args.EnsureOnly("parent", "repo", "rounds", "workers", "thresholds", "matrix", "git",
            "robocopy", "verify-sample", "timeout-minutes", "keep");
        string parent = args.Required("parent");
        string[] repos = args.All("repo").Where(value => value.Length > 0).Select(Path.GetFullPath).ToArray();
        if (repos.Length == 0) throw new ArgumentException("At least one --repo is required.");
        int rounds = args.Int("rounds", 3);
        int verifySample = args.Int("verify-sample", 16);
        if (rounds < 1) throw new ArgumentOutOfRangeException(nameof(rounds), "--rounds must be positive.");
        if (verifySample < 0) throw new ArgumentOutOfRangeException(nameof(verifySample));
        bool keep = args.Flag("keep");
        TimeSpan timeout = TimeSpan.FromMinutes(args.Int("timeout-minutes", 30));
        int defaultWorkers = new CloneOptions().MaxParallelism;

        using var root = new PlanRoot(parent, "e2", keep);
        var parentCaps = ReFS.Probe(root.FullPath);
        if (!parentCaps.SupportsBlockCloning)
            throw new NotSupportedException("E2 requires --parent on a ReFS volume: " + (parentCaps.UnavailableReason ?? parentCaps.FileSystem));
        foreach (string repo in repos)
        {
            if (!Directory.Exists(repo)) throw new DirectoryNotFoundException("Repository not found: " + repo);
            var caps = ReFS.Probe(repo);
            if (!caps.SupportsBlockCloning || caps.VolumeId == null || parentCaps.VolumeId == null ||
                !string.Equals(caps.VolumeId, parentCaps.VolumeId, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Each repository must be on the same ReFS volume as --parent: " + repo);
        }

        Csv.Header("engine", "repo", "index", "files", "dirs", "logicalBytes", "round", "stage",
            "workers", "smallFileBytes", "ms", "allocated", "clonedBytes", "copiedBytes", "fallbacks",
            "mibPerSecond", "verifyMismatches", "enumMs", "creationMs", "copyMs", "cloneMs",
            "slopeMsPerFile", "interceptMs", "r2", "error");
        var fitPoints = new List<(double Files, double Ms)>();
        string clones = root.Sub("clones");
        int failed = 0;

        void Emit(string engine, string repo, int index, TreeStats stats, int round, string stage,
            int workers, int smallFileBytes, BenchTime timing, CloneReport report, int mismatches,
            string error, bool addToFit)
        {
            Csv.Write(engine, repo, index, stats.Files, stats.Directories, stats.Bytes, round, stage,
                workers, smallFileBytes, timing.Ms, timing.AllocatedBytes, report.ClonedBytes, report.CopiedBytes,
                report.ReferenceLimitFallbacks,
                timing.Ms <= 0 ? 0 : stats.Bytes / 1048576.0 / (timing.Ms / 1000.0),
                mismatches < 0 ? "" : mismatches.ToString(CultureInfo.InvariantCulture),
                report.Timings?.Enumeration.TotalMilliseconds ?? 0,
                report.Timings?.Creation.TotalMilliseconds ?? 0,
                report.Timings?.PhysicalCopy.TotalMilliseconds ?? 0,
                report.Timings?.BlockClone.TotalMilliseconds ?? 0,
                "", "", "", error);
            if (addToFit && timing.Ms > 0) fitPoints.Add((stats.Files, timing.Ms));
        }

        void CloneOne(string repo, int index, TreeStats stats, string[] sample, string destination,
            CloneOptions options, int round, string stage, bool addToFit)
        {
            CloneReport report = default;
            BenchTime timing = default;
            string error = "";
            try
            {
                timing = Bench.Time(() => report = ReFS.CloneDirectory(repo, destination, options));
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                Console.Error.WriteLine($"{stage} clone failed: {error}");
            }
            int mismatches = error.Length == 0 && sample.Length > 0 ? Trees.CompareContent(repo, destination, sample) : -1;
            Emit("refs", repo, index, stats, round, stage, options.MaxParallelism, options.SmallFileBytes,
                timing, report, mismatches, error, addToFit);
            if (error.Length > 0) failed++;
            if (!keep)
            {
                try { ReFS.DeleteDirectory(destination); }
                catch (Exception e) { Console.Error.WriteLine("Cleanup failed for " + destination + ": " + e.Message); }
            }
        }

        void Worktree(string repo, int index, TreeStats sourceStats)
        {
            if (!Directory.Exists(Path.Combine(repo, ".git")))
            {
                Emit("worktree", repo, index, sourceStats, 0, "checkout", 0, 0, default, default, -1,
                    "no .git directory; worktree skipped", false);
                return;
            }
            string area = root.Sub("worktree");
            string origin = Path.Combine(area, "origin-" + index.ToString(CultureInfo.InvariantCulture));
            string destination = Path.Combine(area, "checkout-" + index.ToString(CultureInfo.InvariantCulture));
            string log = Path.Combine(root.Sub("logs"), "worktree-" + index.ToString(CultureInfo.InvariantCulture) + ".log");
            string error = "";
            BenchTime timing = default;
            TreeStats stats = default;
            try
            {
                // The original repository stays untouched: worktree metadata is written into this copy.
                ReFS.CloneDirectory(repo, origin, new CloneOptions { Mode = CloneMode.RequireBlockClone, MaxParallelism = defaultWorkers });
                string command = $"git -C {Commands.Quote(origin)} worktree add --detach {Commands.Quote(destination)} HEAD";
                timing = Bench.Time(() => error = RunChecked(command, root.FullPath, log, timeout));
                if (error.Length == 0)
                {
                    stats = Trees.Count(destination);
                    string remove = $"git -C {Commands.Quote(origin)} worktree remove --force {Commands.Quote(destination)}";
                    RunChecked(remove, root.FullPath, log + ".remove", timeout);
                }
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            Emit("worktree", repo, index, stats, 0, "checkout", 0, 0, timing, default, -1, error, false);
            if (error.Length > 0) failed++;
            if (!keep)
            {
                try { ReFS.DeleteDirectory(destination); } catch (IOException) { }
                try { ReFS.DeleteDirectory(origin); } catch (IOException) { }
            }
        }

        void Robocopy(string repo, int index, TreeStats sourceStats)
        {
            if (!OperatingSystem.IsWindows())
            {
                Emit("robocopy", repo, index, sourceStats, 0, "mirror", 0, 0, default, default, -1,
                    "robocopy requires Windows", false);
                return;
            }
            string area = root.Sub("robocopy");
            string destination = Path.Combine(area, "copy-" + index.ToString(CultureInfo.InvariantCulture));
            string log = Path.Combine(root.Sub("logs"), "robocopy-" + index.ToString(CultureInfo.InvariantCulture) + ".log");
            string command = $"robocopy {Commands.Quote(repo)} {Commands.Quote(destination)} " +
                "/MIR /XJ /COPY:DAT /DCOPY:T /R:1 /W:1 /NFL /NDL /NJH /NJS /NP";
            BenchTime timing = default;
            CommandResult result = default;
            try
            {
                timing = Bench.Time(() => result = Commands.Run(command, root.FullPath, log, timeout));
            }
            catch (Exception e)
            {
                Emit("robocopy", repo, index, sourceStats, 0, "mirror", 0, 0, timing, default, -1,
                    e.GetType().Name + ": " + e.Message, false);
                failed++;
                return;
            }
            bool success = result.ExitCode is >= 0 and < 8 && !result.TimedOut;
            TreeStats stats = success ? Trees.Count(destination) : default;
            int mismatches = success && verifySample > 0
                ? Trees.CompareContent(repo, destination, Trees.Sample(repo, verifySample))
                : -1;
            Emit("robocopy", repo, index, stats, 0, "mirror", 0, 0, timing, default, mismatches,
                success ? "" : $"exit {result.ExitCode}; see {result.LogPath}", false);
            if (!success) failed++;
            if (!keep)
            {
                try { ReFS.DeleteDirectory(destination); } catch (IOException) { }
            }
        }

        for (int index = 0; index < repos.Length; index++)
        {
            string repo = repos[index];
            TreeStats stats = Trees.Count(repo);
            string[] sample = Trees.Sample(repo, verifySample);
            Console.Error.WriteLine($"E2 [{index}] {repo}: files={stats.Files} dirs={stats.Directories} bytes={stats.Bytes}");
            for (int round = 1; round <= rounds; round++)
            {
                string destination = Path.Combine(clones, $"{index}-r{round}");
                CloneOne(repo, index, stats, sample, destination,
                    new CloneOptions { Mode = CloneMode.RequireBlockClone, MaxParallelism = defaultWorkers, CollectTimings = true },
                    round, "baseline", true);
            }
            if (args.Flag("matrix"))
            {
                foreach (int threshold in ParseList(args.Get("thresholds", "0,65536"), "thresholds", 0))
                {
                    foreach (int workers in ParseList(args.Get("workers", "1,2,4,8,16"), "workers", 1))
                    {
                        string destination = Path.Combine(clones, $"{index}-w{workers}-t{threshold}");
                        CloneOne(repo, index, stats, sample, destination,
                            new CloneOptions
                            {
                                Mode = CloneMode.RequireBlockClone,
                                MaxParallelism = workers,
                                SmallFileBytes = threshold,
                                CollectTimings = true,
                            }, 1, "matrix", false);
                    }
                }
            }
            if (args.Flag("git")) Worktree(repo, index, stats);
            if (args.Flag("robocopy")) Robocopy(repo, index, stats);
        }

        if (Fit(fitPoints) is { } fit)
        {
            Console.Error.WriteLine($"E2 fit: {fit.Slope:F4} ms/file, intercept {fit.Intercept:F2} ms, R2 {fit.R2:F4}, points {fitPoints.Count}");
            Csv.Write("fit", "all", "", "", "", "", 0, "summary", "", "", "", "", "", "", "", "", "",
                "", "", "", "", fit.Slope, fit.Intercept, fit.R2, "");
        }
        else
        {
            Console.Error.WriteLine("E2 fit: not enough successful baseline clones for a least-squares fit.");
        }

        root.Completed = failed == 0;
        return failed == 0 ? 0 : 1;

        string RunChecked(string command, string workingDirectory, string log, TimeSpan limit)
        {
            var result = Commands.Run(command, workingDirectory, log, limit);
            return result.ExitCode == 0 && !result.TimedOut
                ? ""
                : $"exit {result.ExitCode}{(result.TimedOut ? " (timeout)" : "")}; see {result.LogPath}";
        }
    }

    private static int[] ParseList(string text, string name, int minimum)
    {
        var values = new List<int>();
        foreach (string item in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException("--" + name + " must be a comma-separated list of integers: " + item);
            if (value < minimum) throw new ArgumentOutOfRangeException(nameof(name), "--" + name + " contains " + value + ".");
            values.Add(value);
        }
        if (values.Count == 0) throw new ArgumentException("--" + name + " must not be empty.");
        return values.ToArray();
    }

    private static (double Slope, double Intercept, double R2)? Fit(IReadOnlyList<(double Files, double Ms)> points)
    {
        if (points.Count < 2) return null;
        double meanX = points.Average(point => point.Files), meanY = points.Average(point => point.Ms);
        double sxx = points.Sum(point => (point.Files - meanX) * (point.Files - meanX));
        double sxy = points.Sum(point => (point.Files - meanX) * (point.Ms - meanY));
        if (sxx == 0) return null;
        double slope = sxy / sxx, intercept = meanY - slope * meanX;
        double total = points.Sum(point => (point.Ms - meanY) * (point.Ms - meanY));
        double residual = points.Sum(point => Math.Pow(point.Ms - (intercept + slope * point.Files), 2));
        double r2 = total == 0 ? 1 : 1 - residual / total;
        return (slope, intercept, r2);
    }
}
