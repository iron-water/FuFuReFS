using System.Text.Json;
using FuFuReFS;
using FuFuReFS.Store;

namespace ReadSidecar;

static class Runner
{
    private sealed record Measurement(WorkerReport Report, string Series, int Sample, int Order);

    public static int Run(string[] args)
    {
        if (args.Length == 0) throw new ArgumentException("usage: run <outputDir> [--smoke]");
        string outDir = Path.GetFullPath(args[0]);
        bool smoke = args.Contains("--smoke");
        Directory.CreateDirectory(outDir);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The sidecar sandbox requires Windows and ReFS.");
        var drive = new DriveInfo("R");
        if (drive.DriveFormat != "ReFS") throw new ArgumentException("Expected R: ReFS.");
        string sandbox = Path.Combine(@"R:\", "readsidecar06-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        try { return Execute(sandbox, outDir, smoke, drive.DriveFormat); }
        finally { Delete(sandbox); }
    }

    private static int Execute(string sandbox, string outDir, bool smoke, string filesystem)
    {
        int dirCount = smoke ? 20 : 100, perDir = 10;
        string source = Directory.CreateDirectory(Path.Combine(sandbox, "source")).FullName;
        for (int d = 0; d < dirCount; d++)
        {
            string directory = Directory.CreateDirectory(Path.Combine(source, $"d{d:D3}")).FullName;
            for (int f = 0; f < perDir; f++) File.WriteAllText(Path.Combine(directory, $"f{f}"), $"tiny-{d:D3}-{f}\n");
        }
        Directory.CreateDirectory(Path.Combine(source, "d000", "nested"));
        File.WriteAllText(Path.Combine(source, "d000", "nested", "deep.txt"), "deep\n");
        string editDir = $"d{Math.Min(50, dirCount - 1):D3}";
        string db = Path.Combine(sandbox, "store");
        string sidecarDir = Directory.CreateDirectory(Path.Combine(sandbox, "sidecar")).FullName;
        string expectedDir = Directory.CreateDirectory(Path.Combine(sandbox, "expected")).FullName;

        var store = SnapshotStore.Open(db);
        var gen0 = store.Initialize("main", source);
        GenerationId gen1, gen2;
        using (var workspace = store.Attach("main", source))
        {
            for (int i = 0; i < perDir; i++) File.WriteAllText(Path.Combine(source, editDir, $"f{i}"), $"edit-0-{i}\n");
            gen1 = workspace.Checkpoint().Id;
            if (!store.Publish(workspace, "main", gen0).Published) throw new IOException("Publish failed.");
            File.WriteAllText(Path.Combine(source, editDir, "f1"), "edit-1\n");
            File.WriteAllText(Path.Combine(source, editDir, "new.txt"), "new\n");
            gen2 = workspace.Checkpoint().Id;
            if (!store.Publish(workspace, "main", gen1).Published) throw new IOException("Publish failed.");
        }
        byte[] jsonl = StoreSidecar.ExportJsonLines(store, gen2);
        var rows = StoreSidecar.ParseRows(jsonl);
        File.WriteAllBytes(Path.Combine(expectedDir, "expected.jsonl"), jsonl);
        string lookupPath = Path.Combine("d000", "f0");
        string lookupNew = Path.Combine(editDir, "new.txt");
        string lookupWalk = Path.Combine("d000", "nested", "deep.txt");
        Target MakeTarget(string path)
        {
            var row = rows.Single(r => r.Entry.RelativePath == path);
            return new Target(path, row.Entry.Sha256 ?? throw new InvalidDataException("No digest: " + path), checked((int)row.Entry.Length));
        }
        var listNames = rows.Where(r => Fmt.Comparer.Equals(Path.GetDirectoryName(r.Entry.RelativePath)!, editDir))
            .Select(r => Path.GetFileName(r.Entry.RelativePath)).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var plan = new Plan(db, sidecarDir, "main", gen0.Value, gen1.Value, gen2.Value, rows.Length, store.Manifest(gen2).RootHash,
            MakeTarget(lookupPath), MakeTarget(lookupNew), MakeTarget(lookupWalk), new ListTarget(editDir, listNames));
        File.WriteAllText(Path.Combine(expectedDir, "plan.json"), JsonSerializer.Serialize(plan));

        var env = new Dictionary<string, object?>
        {
            ["runtime"] = Environment.Version.ToString(), ["os"] = Environment.OSVersion.ToString(),
            ["machine"] = Environment.MachineName, ["processors"] = Environment.ProcessorCount,
            ["sandbox"] = sandbox, ["filesystem"] = filesystem, ["mode"] = smoke ? "smoke" : "small",
            ["directories"] = dirCount, ["files_per_directory"] = perDir, ["entries"] = rows.Length,
            ["generations"] = 3, ["chain_depth"] = 3,
            ["command"] = Environment.CommandLine
        };
        Log(env, outDir, "env.json");

        var build = Util.Parse<BuildReport>(Util.Child("build", db, sidecarDir, gen2.Value));
        Log(build);
        Util.WriteCsv(Path.Combine(outDir, "build.csv"),
            ["generation", "entries", "chain", "chain_bytes", "tip_bytes", "chain_ms", "export_ms", "encode_ms", "write_ms",
             "marginal_ms", "build_ms", "verify_ms", "sidecar_bytes", "root_bytes", "pages", "space_ratio", "verified"],
            [BuildRow(build)]);

        var coldCombos = new List<(string Op, string Mode)>
        {
            ("head", "v2"),
            ("lookup", "v2"), ("lookup", "sidecar"),
            ("lookup_new", "v2"), ("lookup_new", "sidecar"),
            ("lookup_walk", "v2"), ("lookup_walk", "sidecar"), ("lookup_walk", "sidecar_walk"),
            ("list", "v2"), ("list", "sidecar"),
            ("full", "v2"), ("full", "sidecar")
        };
        var warmCombos = new List<(string Op, string Mode)>
        {
            ("lookup", "v2"), ("lookup", "sidecar"),
            ("lookup_walk", "v2"), ("lookup_walk", "sidecar_walk"),
            ("list", "v2"), ("list", "sidecar"),
            ("full", "v2"), ("full", "sidecar")
        };
        var reports = new List<Measurement>();
        var raw = new List<string>();
        int order = 0;
        void Series(string name, List<(string Op, string Mode)> combos, bool warm)
        {
            for (int sample = 0; sample < 3; sample++)
            {
                var sequence = sample == 1 ? Enumerable.Reverse(combos).ToList() : combos;
                foreach (var (op, mode) in sequence)
                {
                    var arguments = new List<string> { "worker", op, mode, db, sidecarDir, expectedDir };
                    if (warm) arguments.Add("--warm");
                    string stdout = Util.Child([.. arguments]);
                    raw.Add(stdout);
                    var report = Util.Parse<WorkerReport>(stdout);
                    reports.Add(new Measurement(report, name, sample, order++));
                    Log(report);
                }
            }
        }
        Series("cold", coldCombos, false);
        Series("warm", warmCombos, true);
        File.WriteAllLines(Path.Combine(outDir, "raw.jsonl"), raw);
        Util.WriteCsv(Path.Combine(outDir, "cold.csv"),
            ["series", "op", "mode", "sample", "order", "target", "ms", "content_bytes", "index_bytes", "pages", "items",
             "repeat_median_ms", "repeat_max_ms", "cached_repeat_median_ms", "root_hash_ms", "status", "verified"],
            reports.Select(entry => ColdRow(entry)));

        var diag = new List<object?[]>();
        foreach (string op in new[] { "lookup", "full" })
        {
            string stdout = Util.Child("worker", op, "v2", db, sidecarDir, expectedDir, "--timings", "--once");
            var report = Util.Parse<WorkerReport>(stdout);
            var timings = report.Timings ?? new Dictionary<string, double>();
            diag.Add([op, "v2", report.Ms, Phase(timings, "LoadIndex"), Phase(timings, "ValidateReadIndex")]);
        }
        Util.WriteCsv(Path.Combine(outDir, "diag.csv"), ["op", "mode", "wall_ms", "load_index_ms", "validate_read_index_ms"], diag);

        var amortization = Amortization(reports, build);
        Util.WriteCsv(Path.Combine(outDir, "amortization.csv"),
            ["series", "op", "target", "v2_median_ms", "sidecar_median_ms", "saving_ms", "build_ms", "break_even_reads",
             "marginal_ms", "marginal_break_even_reads", "sidecar_bytes", "chain_bytes", "space_ratio",
             "v2_repeat_median_ms", "sidecar_repeat_median_ms", "sidecar_cached_repeat_median_ms"], amortization);
        foreach (var row in amortization) Console.WriteLine(JsonSerializer.Serialize(row));

        var verify = Verify.All(sandbox);
        Util.WriteCsv(Path.Combine(outDir, "verify.csv"), ["check", "status", "rejected", "v2_result", "rebuilt", "notes"],
            verify.Select(row => (object?[])[row.Check, row.Status, row.Rejected, row.V2Result, row.Rebuilt, row.Notes]));
        foreach (var row in verify) Console.WriteLine(JsonSerializer.Serialize(row));

        Log(new Dictionary<string, object?> { ["tables"] = new[] { "build.csv", "cold.csv", "diag.csv", "amortization.csv", "verify.csv", "raw.jsonl" } });
        return 0;
    }

    private static double Phase(Dictionary<string, double> timings, string phase) => timings.TryGetValue(phase, out double value) ? value : 0;

    private static object?[] BuildRow(BuildReport build) =>
    [
        build.Generation, build.Entries, build.Chain, build.ChainBytes, build.TipBytes, build.ChainMs, build.ExportMs,
        build.EncodeMs, build.WriteMs, build.MarginalMs, build.BuildMs, build.VerifyMs, build.SidecarBytes, build.RootBytes,
        build.Pages, build.SidecarBytes / (double)build.ChainBytes, build.Verified
    ];

    private static object?[] ColdRow(Measurement entry)
    {
        var report = entry.Report;
        return
        [
            entry.Series, report.Op, report.Mode, entry.Sample, entry.Order, report.Target, report.Ms, report.ContentBytes,
            report.IndexBytes, report.Pages, report.Items,
            report.RepeatMs.Length == 0 ? null : Util.Median(report.RepeatMs),
            report.RepeatMs.Length == 0 ? null : report.RepeatMs.Max(),
            report.CachedRepeatMs is { Length: > 0 } cached ? Util.Median(cached) : null,
            report.RootHashMs, report.Status, report.Verified
        ];
    }

    private static List<object?[]> Amortization(List<Measurement> reports, BuildReport build)
    {
        var pairs = new (string Series, string Op, string Label, string V2Mode, string SidecarMode)[]
        {
            ("cold", "lookup", "lookup", "v2", "sidecar"),
            ("cold", "lookup_new", "lookup_new", "v2", "sidecar"),
            ("cold", "lookup_walk", "lookup_walk", "v2", "sidecar_walk"),
            ("cold", "list", "list", "v2", "sidecar"),
            ("cold", "full", "full", "v2", "sidecar"),
            ("warm", "lookup", "lookup", "v2", "sidecar"),
            ("warm", "lookup_walk", "lookup_walk", "v2", "sidecar_walk"),
            ("warm", "list", "list", "v2", "sidecar"),
            ("warm", "full", "full", "v2", "sidecar")
        };
        var rows = new List<object?[]>();
        foreach (var (series, op, label, v2Mode, sidecarMode) in pairs)
        {
            var v2 = reports.Where(r => r.Series == series && r.Report.Op == op && r.Report.Mode == v2Mode).Select(r => r.Report).ToArray();
            var sidecar = reports.Where(r => r.Series == series && r.Report.Op == op && r.Report.Mode == sidecarMode).Select(r => r.Report).ToArray();
            double v2Median = Util.Median(v2.Select(r => r.Ms));
            double sidecarMedian = Util.Median(sidecar.Select(r => r.Ms));
            double saving = v2Median - sidecarMedian;
            double cached = sidecar.Where(r => r.CachedRepeatMs is { Length: > 0 }).Select(r => Util.Median(r.CachedRepeatMs!)).DefaultIfEmpty(0).Average();
            rows.Add(
            [
                series, label, v2[0].Target, v2Median, sidecarMedian, saving, build.BuildMs,
                saving > 0 ? Math.Ceiling(build.BuildMs / saving) : -1, build.MarginalMs,
                saving > 0 ? Math.Ceiling(build.MarginalMs / saving) : -1, build.SidecarBytes, build.ChainBytes,
                build.SidecarBytes / (double)build.ChainBytes,
                Util.Median(v2.Select(r => Util.Median(r.RepeatMs))),
                Util.Median(sidecar.Select(r => Util.Median(r.RepeatMs))),
                cached
            ]);
        }
        return rows;
    }

    private static void Log(object? report, string? directory = null, string? file = null)
    {
        string text = JsonSerializer.Serialize(report);
        Console.WriteLine(text);
        if (directory != null && file != null) File.WriteAllText(Path.Combine(directory, file), text + "\n");
    }

    private static void Delete(string sandbox)
    {
        try { ReFS.DeleteDirectory(sandbox); }
        catch (Exception)
        {
            foreach (string path in Directory.EnumerateFiles(sandbox, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, FileAttributes.Normal);
            Directory.Delete(sandbox, true);
        }
    }
}
