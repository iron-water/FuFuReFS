using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using FuFuReFS;
using FuFuReFS.Store;

namespace StoreScale;

// Large-project scale probe. Every run exclusively creates one random child below --root and
// touches nothing outside it. Only public SnapshotStore APIs that already exist at 01a3007 are
// used, so the same source builds and runs on the old commit for comparison.
internal static class Program
{
    private const string Usage = "Usage: StoreScale --root <existing parent directory> [--files 10000] [--rounds 3]";
    private const string Header = "round,files,dirs,file_bytes,fs,block_clone," +
        "init_ms,branch_ms,change_ms,diff_ms,cold_ms,reuse_prime_ms,reuse_ms,deferred_ms,drain_ms,cleanup_ms," +
        "total_ms,verify_ms,wall_ms," +
        "reuse_hit,adopted,recycled,recycle_misses,cold_rents,queued,reclaim_bytes," +
        "diff_paths,changed_path,content_sha256,verify_files,verified";

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (!TryRead(args, out string parent, out int files, out int rounds, out string? problem))
        {
            Console.Error.WriteLine("StoreScale: " + problem);
            return 2;
        }

        // Exclusive creation: a fresh GUID name that must not exist yet, never an existing path.
        string root = Path.Combine(parent, "ff-scale-" + Guid.NewGuid().ToString("N"));
        bool created = OperatingSystem.IsWindows() ? CreateDirectoryW(root, 0) : mkdir(root, 0x1c0) == 0;
        if (!created)
        {
            Console.Error.WriteLine($"Cannot create exclusive test directory (error {Marshal.GetLastPInvokeError()}) {root}");
            return 1;
        }
        int code = 0;
        try
        {
            using (var owner = new FileStream(Path.Combine(root, "owner.marker"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                owner.Write("FuFuReFS StoreScale\n"u8);
            code = await RunAsync(root, files, rounds);
        }
        catch (Exception error) { Console.Error.WriteLine("StoreScale failed: " + error); code = 1; }
        finally
        {
            // Only the directory created above is removed. Siblings and --root itself stay untouched.
            try { ReFS.DeleteDirectory(root); }
            catch (Exception error) { Console.Error.WriteLine("StoreScale cleanup failed for " + root + ": " + error.Message); code = 1; }
        }
        return code;
    }

    // Never run recursive cleanup on a pre-existing directory, even if another process wins creation.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint attributes);
    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private static bool TryRead(string[] args, out string parent, out int files, out int rounds, out string? problem)
    {
        parent = "";
        files = 10_000;
        rounds = 3;
        problem = null;
        if (args.Length == 0 || args.Length % 2 != 0) { problem = Usage; return false; }
        string? given = null;
        for (int i = 0; i < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--root": given = value; break;
                case "--files":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out files)) { problem = "--files expects an integer. " + Usage; return false; }
                    break;
                case "--rounds":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out rounds)) { problem = "--rounds expects an integer. " + Usage; return false; }
                    break;
                default: problem = "Unknown argument " + args[i] + ". " + Usage; return false;
            }
        }
        if (string.IsNullOrWhiteSpace(given)) { problem = "--root is required. " + Usage; return false; }
        if (files < 1 || rounds < 1) { problem = "--files and --rounds must be at least 1. " + Usage; return false; }
        parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given));
        if (!Directory.Exists(parent)) { problem = "--root parent directory not found: " + parent; return false; }
        return true;
    }

    private static async Task<int> RunAsync(string root, int files, int rounds)
    {
        var options = StoreStress.Configure("STORE_SCALE_WORKERS", out _);
        var caps = ReFS.Probe(root);
        string fs = caps.FileSystem ?? "unknown";
        string changed = Workload.RelativeName(files / 2);
        var meta = new Metadata(files, Workload.DirectoryCount(files), fs, caps.SupportsBlockCloning, changed);

        // Shared immutable input. Created once and excluded from every timed row.
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var populate = Stopwatch.StartNew();
        Workload.Populate(source, files);
        double populateMs = populate.Elapsed.TotalMilliseconds;
        string sourceRoot = ReFS.CaptureManifest(source, hashContents: true).RootHash;
        Console.Error.WriteLine($"StoreScale root={root} fs={fs} block_clone={caps.SupportsBlockCloning} cluster={caps.ClusterBytes} " +
            $"files={files} dirs={meta.Dirs} file_bytes={Workload.FileBytes} changed={changed} rounds={rounds} " +
            $"populate_ms={populateMs:F3} source_root={sourceRoot}");

        Console.WriteLine(Header);
        var rows = new List<Row>();
        string? digest = null;
        for (int round = 1; round <= rounds; round++)
        {
            // Start every round from a collected heap; stores, indexes and workspaces are per round.
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var row = await Workload.RunAsync(round, root, source, sourceRoot, meta, options);
            if (digest == null) digest = row.ContentDigest;
            else if (digest != row.ContentDigest) throw new InvalidDataException("Rounds disagree on the expected content digest.");
            rows.Add(row);
            Console.WriteLine(meta.Line(round.ToString(CultureInfo.InvariantCulture), row));
            Console.Out.Flush();
            // Remove only this round's own directory; the shared source stays for the remaining rounds.
            ReFS.DeleteDirectory(Workload.RoundDirectory(root, round));
        }
        Console.WriteLine(meta.Line("median", Row.Median(rows)));
        return 0;
    }
}

internal sealed record Metadata(int Files, int Dirs, string Fs, bool BlockClone, string ChangedPath)
{
    internal string Line(string round, Row row) => string.Join(',',
        round, Files, Dirs, Workload.FileBytes, Fs, BlockClone,
        Ms(row.InitMs), Ms(row.BranchMs), Ms(row.ChangeMs), Ms(row.DiffMs), Ms(row.ColdMs),
        Ms(row.ReusePrimeMs), Ms(row.ReuseMs), Ms(row.DeferredMs), Ms(row.DrainMs), Ms(row.CleanupMs),
        Ms(row.TotalMs), Ms(row.VerifyMs), Ms(row.WallMs),
        row.ReuseHit, row.Adopted, row.Recycled, row.RecycleMisses, row.ColdRents, row.Queued, row.ReclaimBytes,
        row.DiffPaths, ChangedPath, row.ContentDigest, Files, true);

    private static string Ms(double value) => value.ToString("F3", CultureInfo.InvariantCulture);
}

internal sealed record Row(
    double InitMs, double BranchMs, double ChangeMs, double DiffMs, double ColdMs,
    double ReusePrimeMs, double ReuseMs, double DeferredMs, double DrainMs, double CleanupMs,
    double TotalMs, double VerifyMs, double WallMs,
    bool ReuseHit, long Adopted, long Recycled, long RecycleMisses, long ColdRents,
    bool Queued, long ReclaimBytes, int DiffPaths, string ContentDigest)
{
    internal static Row Median(IReadOnlyList<Row> rows)
    {
        if (rows.Count == 0) throw new InvalidOperationException("No samples.");
        double M(Func<Row, double> pick) => MedianOf(rows.Select(pick));
        long L(Func<Row, long> pick) => (long)Math.Round(MedianOf(rows.Select(r => (double)pick(r))), MidpointRounding.AwayFromZero);
        return new(M(r => r.InitMs), M(r => r.BranchMs), M(r => r.ChangeMs), M(r => r.DiffMs), M(r => r.ColdMs),
            M(r => r.ReusePrimeMs), M(r => r.ReuseMs), M(r => r.DeferredMs), M(r => r.DrainMs), M(r => r.CleanupMs),
            M(r => r.TotalMs), M(r => r.VerifyMs), M(r => r.WallMs),
            rows.All(r => r.ReuseHit), L(r => r.Adopted), L(r => r.Recycled), L(r => r.RecycleMisses), L(r => r.ColdRents),
            rows.All(r => r.Queued), L(r => r.ReclaimBytes), (int)L(r => r.DiffPaths),
            rows.Select(r => r.ContentDigest).Distinct().Single());
    }

    private static double MedianOf(IEnumerable<double> values)
    {
        double[] sorted = values.ToArray();
        if (sorted.Length == 0) throw new InvalidOperationException("No samples.");
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
