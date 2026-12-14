using System.Globalization;
using System.Text.RegularExpressions;
using FuFuReFS;

// E3: build-cache behaviour across path changes. The user's source and command are never touched
// in place: every build runs inside a private ReFS clone below the planning root. Stages are:
// template copy -> original-path build and warm rebuild -> clone-with-outputs build -> staged build
// -> rename to final path and build again. Elapsed time alone is not evidence of a cache hit; the
// optional --hit-pattern records whether the command's own output says so, and raw logs are kept.
internal static class E3BuildCache
{
    public static int Run(Args args)
    {
        args.EnsureOnly("parent", "source", "command", "hit-pattern", "exclude", "rounds",
            "timeout-minutes", "sample", "keep");
        string parent = args.Required("parent");
        string source = Path.GetFullPath(args.Required("source"));
        string command = args.Required("command");
        int rounds = args.Int("rounds", 2);
        int sampleCount = args.Int("sample", 32);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException("Source directory not found: " + source);
        if (rounds < 1) throw new ArgumentOutOfRangeException(nameof(rounds), "--rounds must be positive.");
        if (sampleCount is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(sampleCount), "--sample must be between 0 and 1000.");
        bool keep = args.Flag("keep");
        TimeSpan timeout = TimeSpan.FromMinutes(args.Int("timeout-minutes", 60));
        string[] excludes = args.All("exclude").Where(value => value.Length > 0).ToArray();
        string? hitPattern = args.Get("hit-pattern");
        Regex? hitRegex = null;
        if (hitPattern != null)
        {
            try { hitRegex = new Regex(hitPattern, RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(2)); }
            catch (ArgumentException e) { throw new ArgumentException("Invalid --hit-pattern: " + e.Message, e); }
        }

        using var root = new PlanRoot(parent, "e3", keep);
        var caps = ReFS.Probe(root.FullPath);
        if (!caps.SupportsBlockCloning)
            throw new NotSupportedException("E3 requires --parent on a ReFS volume: " + (caps.UnavailableReason ?? caps.FileSystem));

        string logs = root.Sub("logs");
        var cloneOptions = new CloneOptions
        {
            Mode = CloneMode.RequireBlockClone,
            MaxParallelism = new CloneOptions().MaxParallelism,
            // Only filter the input. Subsequent copies must include bin/obj/target from the first build.
        };
        Csv.Header("stage", "path", "ms", "allocated", "clonedBytes", "copiedBytes", "exitCode",
            "outputLines", "hitPattern", "timedOut", "templateMetadataMismatches", "log");
        int failed = 0;

        string template = Path.Combine(root.FullPath, "template");
        CloneReport templateReport = default;
        BenchTime templateTiming = default;
        try
        {
            // The first copy may cross volumes if the source is elsewhere; subsequent workspaces are
            // cloned from this ReFS-resident template and therefore use block cloning.
            templateTiming = Bench.Time(() => templateReport = ReFS.CloneDirectory(source, template,
                cloneOptions with { Mode = CloneMode.Auto, Exclude = excludes }));
        }
        catch (Exception e)
        {
            Csv.Write("template-copy", template, "", "", "", "", "", "", "", "", "", e.GetType().Name + ": " + e.Message);
            throw;
        }
        TreeStats stats = Trees.Count(template);
        string[] sample = Trees.Sample(template, sampleCount);
        Console.Error.WriteLine($"E3: template copied from {source}: files={stats.Files} dirs={stats.Directories} " +
            $"bytes={stats.Bytes} cloned={templateReport.ClonedBytes} copied={templateReport.CopiedBytes}");
        Csv.Write("template-copy", template, templateTiming.Ms, templateTiming.AllocatedBytes,
            templateReport.ClonedBytes, templateReport.CopiedBytes, "", "", "", "", 0, "");

        void EmitClone(string stage, string path, BenchTime timing, CloneReport report)
        {
            int mismatches = sample.Length > 0 ? Trees.CompareMetadata(template, path, sample) : 0;
            Csv.Write(stage, path, timing.Ms, timing.AllocatedBytes, report.ClonedBytes, report.CopiedBytes,
                "", "", "", "", mismatches, "");
        }

        void Clone(string from, string to, string stage)
        {
            CloneReport report = default;
            BenchTime timing = default;
            string? error = null;
            try
            {
                timing = Bench.Time(() => report = ReFS.CloneDirectory(from, to, cloneOptions));
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                failed++;
            }
            EmitClone(stage, to, timing, report);
            if (error != null) throw new IOException($"Clone {stage} failed: {error}");
        }

        int RunStage(string stage, string work)
        {
            string log = Path.Combine(logs, stage + ".log");
            CommandResult result = default;
            BenchTime timing = default;
            try
            {
                timing = Bench.Time(() => result = Commands.Run(command, work, log, timeout));
            }
            catch (Exception e)
            {
                Csv.Write(stage, work, "", "", "", "", "", "", "", "", "", e.GetType().Name + ": " + e.Message);
                failed++;
                return 1;
            }
            int mismatches = sample.Length > 0 ? Trees.CompareMetadata(template, work, sample) : 0;
            string hit = hitRegex is null ? "" : hitRegex.IsMatch(result.Output) ? "true" : "false";
            Csv.Write(stage, work, timing.Ms, timing.AllocatedBytes, "", "", result.ExitCode, result.Lines,
                hit, result.TimedOut, mismatches, result.LogPath);
            if (result.ExitCode != 0 || result.TimedOut)
            {
                failed++;
                Console.Error.WriteLine($"{stage}: command failed ({(result.TimedOut ? "timeout" : "exit " + result.ExitCode.ToString(CultureInfo.InvariantCulture))}); see {result.LogPath}");
            }
            return result.ExitCode;
        }

        // Original-path baseline (a private copy at a stable path, not the user's live repository).
        string original = Path.Combine(root.FullPath, "original");
        Clone(template, original, "original-clone");
        RunStage("original-cold", original);
        for (int round = 1; round <= rounds; round++) RunStage("original-warm-" + round.ToString(CultureInfo.InvariantCulture), original);

        // A cloned workspace that also contains the build outputs produced above.
        string cloned = Path.Combine(root.FullPath, "cloned");
        Clone(original, cloned, "cloned-workspace-copy");
        RunStage("cloned-path", cloned);

        // Staged build, then the same tree moved to its final path before rebuilding.
        string stage = Path.Combine(root.FullPath, "stage");
        string final = Path.Combine(root.FullPath, "final");
        Clone(template, stage, "staged-workspace-copy");
        RunStage("staged-cold", stage);
        BenchTime moveTiming = Bench.Time(() => Directory.Move(stage, final));
        int moveMismatches = sample.Length > 0 ? Trees.CompareMetadata(template, final, sample) : 0;
        Csv.Write("staged-move", final, moveTiming.Ms, moveTiming.AllocatedBytes, "", "", "", "", "", "",
            moveMismatches, "");
        RunStage("staged-moved", final);

        root.Completed = failed == 0;
        return failed == 0 ? 0 : 1;
    }
}
