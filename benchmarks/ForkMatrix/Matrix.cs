using System.Diagnostics;
using System.Globalization;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.ForkMatrix;

internal static class MatrixCommand
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("Missing parent directory. Usage: ForkMatrix <parent> [options]");
        string parent = Path.GetFullPath(args[0]);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Parent directory not found: " + parent);
        var options = Options.Parse(args[1..]);
        options.Allow("concurrency", "shapes", "repeats", "files", "bytes", "keep");
        int[] levels = options.IntList("concurrency", 1, 64, 1, 2, 4);
        string[] shapes = options.Shapes("shapes", Data.Shapes);
        int repeats = options.Int("repeats", 1, 1, 20);
        int files = options.Int("files", 64, 1, 20_000);
        int bytes = options.Int("bytes", 1024, 1, 1_048_576);
        if ((long)files * bytes > 1L << 30)
            throw new ArgumentOutOfRangeException("--files/--bytes", (long)files * bytes, "files*bytes must not exceed 1073741824");
        var volume = ReFS.Probe(parent);
        if (!volume.SupportsBlockCloning)
            throw new NotSupportedException("ForkMatrix requires a ReFS volume with block cloning: " + parent +
                (string.IsNullOrEmpty(volume.UnavailableReason) ? "" : " (" + volume.UnavailableReason + ")"));

        using var sandbox = Sandbox.Create(parent, options.Flag("keep"));
        var report = new MatrixReport();
        report.Info(files, bytes,
            "runtime=" + Environment.Version + ";os=" + Environment.OSVersion + ";cpus=" + Environment.ProcessorCount +
            ";filesystem=" + (volume.FileSystem ?? "-") + ";clusterBytes=" + volume.ClusterBytes.ToString(CultureInfo.InvariantCulture) +
            ";blockClone=" + (volume.SupportsBlockCloning ? "true" : "false") +
            ";devDrive=" + (volume.IsDevDrive?.ToString() ?? "-") +
            ";sandbox=" + sandbox.Root +
            ";concurrency=" + string.Join('|', levels.Select(level => level.ToString(CultureInfo.InvariantCulture))) +
            ";shapes=" + string.Join('|', shapes) + ";repeats=" + repeats.ToString(CultureInfo.InvariantCulture));

        bool complete = false;
        try
        {
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string shape in shapes)
            {
                string source = sandbox.PathOf("source-" + shape);
                Data.Seed(source, shape, files, bytes);
                sources[shape] = source;
            }

            // One tiny run in the largest requested concurrency warms JIT and volume paths; it is reported
            // separately and never contributes to candidate scores.
            int warmFiles = Math.Min(files, 16);
            int warmBytes = Math.Min(bytes, 64);
            int warmConcurrency = levels[^1];
            string warmSource = sandbox.PathOf("warmup-source");
            Data.Seed(warmSource, shapes[0], warmFiles, warmBytes);
            var warmup = RunTrial(sandbox, shapes[0], warmSource, warmConcurrency, 0, warmFiles, warmBytes, 0);
            report.Warmup(warmup, warmFiles, warmBytes);

            var trials = new List<TrialResult>();
            int serial = 0;
            for (int repeat = 1; repeat <= repeats; repeat++)
            {
                // Alternate candidate order on even repeats to reduce systematic warm-up bias.
                int[] order = repeat % 2 == 1 ? levels : [.. levels.Reverse()];
                foreach (string shape in shapes)
                    foreach (int concurrency in order)
                    {
                        var trial = RunTrial(sandbox, shape, sources[shape], concurrency, repeat, files, bytes, ++serial);
                        trials.Add(trial);
                        report.Trial(trial, files, bytes);
                    }
            }

            var scores = new List<(int Concurrency, double Score, bool Valid)>();
            foreach (int concurrency in levels)
            {
                var medians = new List<(string Shape, double Median)>();
                foreach (string shape in shapes)
                {
                    var values = trials.Where(trial => trial.Concurrency == concurrency && trial.Shape == shape)
                        .Select(trial => trial.TotalMs).OrderBy(value => value).ToList();
                    medians.Add((shape, Median(values)));
                }
                int trialCount = trials.Count(trial => trial.Concurrency == concurrency);
                int failed = trials.Count(trial => trial.Concurrency == concurrency && !trial.Verified);
                bool valid = trialCount == shapes.Length * repeats && failed == 0;
                double score = medians.Sum(entry => entry.Median);
                scores.Add((concurrency, score, valid));
                string detail = "shapeMedians=" +
                    string.Join('|', medians.Select(entry => entry.Shape + ":" + entry.Median.ToString("F3", CultureInfo.InvariantCulture))) +
                    ";trials=" + trialCount.ToString(CultureInfo.InvariantCulture) +
                    ";failed=" + failed.ToString(CultureInfo.InvariantCulture) + ";rule=sumOfShapeMedians";
                report.Score(concurrency, repeats, files, bytes, score, valid, detail);
            }

            int? selected = scores.Where(score => score.Valid).OrderBy(score => score.Score)
                .Select(score => (int?)score.Concurrency).FirstOrDefault();
            if (selected is int chosen)
            {
                double best = scores.First(score => score.Concurrency == chosen).Score;
                report.Selected(chosen, files, bytes, best,
                    "rule=minSumOfShapeMedians;scoreMs=" + best.ToString("F3", CultureInfo.InvariantCulture) +
                    ";candidates=" + string.Join('|', levels.Select(level => level.ToString(CultureInfo.InvariantCulture))) +
                    ";repeats=" + repeats.ToString(CultureInfo.InvariantCulture));
                foreach (string shape in shapes)
                {
                    string source = sandbox.PathOf("verify-source-" + shape);
                    Data.Seed(source, shape, files, bytes);
                    var verification = RunVerification(sandbox, shape, source, chosen, files, bytes);
                    report.Verify(verification, files, bytes);
                }
            }
            else
            {
                Console.Error.WriteLine("forkmatrix: no valid candidate; independent verification skipped");
            }
            complete = true;
            return report.Summarize(selected?.ToString(CultureInfo.InvariantCulture));
        }
        finally
        {
            sandbox.Complete = complete;
        }
    }

    private static TrialResult RunTrial(Sandbox sandbox, string shape, string source, int concurrency, int repeat,
        int files, int bytes, int serial)
    {
        string tag = shape + "-c" + concurrency.ToString(CultureInfo.InvariantCulture) + "-r" +
            repeat.ToString(CultureInfo.InvariantCulture) + "-" + serial.ToString(CultureInfo.InvariantCulture);
        string storePath = sandbox.PathOf("trial-store-" + tag);
        string workspacePath = sandbox.PathOf("trial-ws-" + tag);
        var store = SnapshotStore.Open(storePath, new StoreOptions { CloneOptions = new CloneOptions { MaxParallelism = concurrency } });
        GenerationId initial = store.Initialize("main", source);
        var failures = new List<string>();
        Workspace? workspace = null;
        double forkMs = 0, checkpointMs = 0, destroyMs = 0;
        int changed = -1;
        int delta = Math.Max(1, files / 4);
        Checkpoint? checkpoint = null;
        try
        {
            var watch = Stopwatch.StartNew();
            workspace = store.Fork("main", workspacePath);
            forkMs = watch.Elapsed.TotalMilliseconds;
            if (workspace.Base != initial) failures.Add("base");
            AddFailure(failures, Verifier.Tree(workspace.Root, shape, files, bytes, _ => 0), "fork-content");
            AddFailure(failures, Verifier.Generation(store, initial, workspace.Root, shape, files, bytes, _ => 0, false, Array.Empty<int>()),
                "fork-generation");

            var edited = new HashSet<int>();
            for (int index = 0; index < delta; index++)
            {
                int file = (int)((long)index * files / delta);
                edited.Add(file);
                string path = Path.Combine(workspace.Root, Data.Relative(shape, file));
                File.WriteAllBytes(path, Data.Content(shape, file, 1, bytes));
            }
            watch.Restart();
            checkpoint = workspace.Checkpoint();
            checkpointMs = watch.Elapsed.TotalMilliseconds;
            changed = checkpoint.ChangedPaths;
            if (checkpoint.Id == initial) failures.Add("checkpoint-id");
            if (checkpoint.ChangedPaths != delta)
                failures.Add("changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + delta.ToString(CultureInfo.InvariantCulture));
            if (workspace.Current != checkpoint.Id) failures.Add("current");
            AddFailure(failures, Verifier.Tree(workspace.Root, shape, files, bytes, index => edited.Contains(index) ? 1 : 0),
                "checkpoint-content");
            AddFailure(failures, Verifier.Generation(store, checkpoint.Id, workspace.Root, shape, files, bytes,
                index => edited.Contains(index) ? 1 : 0, false, edited), "checkpoint-generation");
        }
        finally
        {
            try
            {
                if (workspace != null)
                {
                    var watch = Stopwatch.StartNew();
                    workspace.Destroy();
                    destroyMs = watch.Elapsed.TotalMilliseconds;
                    if (Directory.Exists(workspacePath)) failures.Add("workspace-not-deleted");
                }
            }
            finally
            {
                Sandbox.DeleteTree(storePath);
            }
        }
        return new TrialResult(shape, concurrency, repeat, forkMs, checkpointMs, forkMs + checkpointMs, destroyMs, changed,
            failures.Count == 0, Describe(checkpoint, failures));
    }

    private static TrialResult RunVerification(Sandbox sandbox, string shape, string source, int concurrency,
        int files, int bytes)
    {
        string tag = shape + "-c" + concurrency.ToString(CultureInfo.InvariantCulture);
        string storePath = sandbox.PathOf("verify-store-" + tag);
        string workspacePath = sandbox.PathOf("verify-ws-" + tag);
        var store = SnapshotStore.Open(storePath, new StoreOptions { CloneOptions = new CloneOptions { MaxParallelism = concurrency } });
        GenerationId initial = store.Initialize("main", source);
        var failures = new List<string>();
        Workspace? workspace = null;
        double forkMs = 0, checkpointMs = 0, destroyMs = 0;
        int changed = -1;
        Checkpoint? checkpoint = null;
        try
        {
            var watch = Stopwatch.StartNew();
            workspace = store.Fork("main", workspacePath);
            forkMs = watch.Elapsed.TotalMilliseconds;
            if (workspace.Base != initial) failures.Add("base");
            AddFailure(failures, Verifier.Tree(workspace.Root, shape, files, bytes, _ => 0), "fork-content");
            AddFailure(failures, Verifier.Generation(store, initial, workspace.Root, shape, files, bytes, _ => 0, true, null),
                "initial-generation");

            for (int index = 0; index < files; index++)
            {
                string path = Path.Combine(workspace.Root, Data.Relative(shape, index));
                File.WriteAllBytes(path, Data.Content(shape, index, 1, bytes));
            }
            watch.Restart();
            checkpoint = workspace.Checkpoint();
            checkpointMs = watch.Elapsed.TotalMilliseconds;
            changed = checkpoint.ChangedPaths;
            if (checkpoint.Id == initial) failures.Add("checkpoint-id");
            if (checkpoint.ChangedPaths != files)
                failures.Add("changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + files.ToString(CultureInfo.InvariantCulture));
            if (workspace.Current != checkpoint.Id) failures.Add("current");
            AddFailure(failures, Verifier.Tree(workspace.Root, shape, files, bytes, _ => 1), "checkpoint-content");
            AddFailure(failures, Verifier.Generation(store, checkpoint.Id, workspace.Root, shape, files, bytes, _ => 1, true, null),
                "checkpoint-generation");
        }
        finally
        {
            try
            {
                if (workspace != null)
                {
                    var watch = Stopwatch.StartNew();
                    workspace.Destroy();
                    destroyMs = watch.Elapsed.TotalMilliseconds;
                    if (Directory.Exists(workspacePath)) failures.Add("workspace-not-deleted");
                }
            }
            finally
            {
                Sandbox.DeleteTree(storePath);
            }
        }
        return new TrialResult(shape, concurrency, 1, forkMs, checkpointMs, forkMs + checkpointMs, destroyMs, changed,
            failures.Count == 0, Describe(checkpoint, failures) + ";edits=all");
    }

    private static void AddFailure(List<string> failures, string details, string label)
    {
        if (details.Length != 0) failures.Add(label + ":" + details);
    }

    private static string Describe(Checkpoint? checkpoint, IReadOnlyList<string> failures)
    {
        string detail = checkpoint == null
            ? "checkpoint=none"
            : "incremental=" + (checkpoint.Incremental ? "true" : "false") +
              ";fallback=" + (checkpoint.FallbackReason ?? "-") +
              ";journal=" + checkpoint.JournalRecords.ToString(CultureInfo.InvariantCulture) +
              ";hashed=" + checkpoint.HashedFiles.ToString(CultureInfo.InvariantCulture) +
              ";reused=" + checkpoint.ReusedHashes.ToString(CultureInfo.InvariantCulture) +
              ";scannedDirs=" + checkpoint.ScannedDirectories.ToString(CultureInfo.InvariantCulture);
        if (failures.Count > 0) detail += ";errors=" + string.Join('|', failures);
        return detail;
    }

    private static double Median(List<double> sorted)
    {
        if (sorted.Count == 0) return double.NaN;
        int middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
