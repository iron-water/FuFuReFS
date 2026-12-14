using System.Globalization;
using FuFuReFS.FollowUp;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
{
    Usage();
    return 0;
}

try
{
    return await Commands.RunAsync(args);
}
catch (Exception exception)
{
    Console.Error.WriteLine("followup: " + exception.GetType().Name + ": " + exception.Message);
    return 1;
}

static void Usage()
{
    Console.WriteLine("Usage: FollowUp <command> <parent> [options]");
    Console.WriteLine();
    Console.WriteLine("Follow-up probes for FuFuReFS.Store. Every command creates its own");
    Console.WriteLine("<parent>/ff-followup-<command>-<guid> tree, uses tiny deterministic files by default,");
    Console.WriteLine("checks content with SHA-256 and deletes its tree on completion (--keep retains it).");
    Console.WriteLine();
    Console.WriteLine("  checkpoints   time mkdir, one-file edit and rename of a 100-file directory;");
    Console.WriteLine("                report Checkpoint.Incremental, ChangedPaths and JournalRecords");
    Console.WriteLine("  warm          publish repeatedly, then rent warm-pool and direct-fork workspaces");
    Console.WriteLine("                at the same head; report ColdRents ratio and latency");
    Console.WriteLine("  merge         plan a three-way merge and record ContentMerge and Conflict counts");
#if STREAM_MERGE
    Console.WriteLine("  stream        bound and stream three inputs of --mib N MiB each (default 1)");
#endif
    Console.WriteLine();
    Console.WriteLine("checkpoints options:");
    Console.WriteLine("  --files N          base file count (default 200, 300000 supported)");
    Console.WriteLine("  --checks LIST      subset of mkdir,modify,rename (default all three)");
    Console.WriteLine("  --full-verify      hash every workspace file against the generation after each checkpoint");
    Console.WriteLine();
    Console.WriteLine("warm options:");
    Console.WriteLine("  --files N          base file count (default 200, 300000 supported)");
    Console.WriteLine("  --publishes N      number of publish/rent rounds (default 6)");
    Console.WriteLine("  --rents-per-publish N  rents after each publish (default 1)");
    Console.WriteLine("  --interval-ms N    pace publishes, 6000 for ten per minute (default 0)");
    Console.WriteLine("  --warm-every N     pre-warm the pool every N publishes (default 2, other rounds use idle slots if available)");
    Console.WriteLine("  --warm-capacity N  warm entries (default 1; 0 disables pre-building)");
    Console.WriteLine("  --warm-concurrency N  concurrent warm builds per pool (default 1)");
    Console.WriteLine("  --queue-limit N    bounded warm request queue (default 4)");
    Console.WriteLine("  --verify-files N   files sampled and hashed after each rent (default 3)");
    Console.WriteLine();
    Console.WriteLine("merge options:");
    Console.WriteLine("  (none beyond --keep)");
    Console.WriteLine();
    Console.WriteLine("Common options:");
    Console.WriteLine("  --keep             keep the isolated data tree for inspection");
    Console.WriteLine();
    Console.WriteLine("Build against another checkout with the MSBuild property:");
    Console.WriteLine("  -p:FuFuReFSSourceRoot=<checkout>\\src");
    Console.WriteLine("For example the e31ecff baseline:");
    Console.WriteLine("  dotnet build benchmarks\\FollowUp\\FollowUp.csproj -c Release -p:FuFuReFSSourceRoot=C:\\checkouts\\FuFuReFS-e31ecff\\src");
}

internal static class Commands
{
    public static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (args.Length < 2)
            throw new ArgumentException("Missing parent directory. Usage: FollowUp " + command + " <parent> [options]");
        string parent = Path.GetFullPath(args[1]);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Parent directory not found: " + parent);
        var options = Options.Parse(args[2..]);
        var report = new Report();
        switch (command)
        {
#if STREAM_MERGE
            case "stream":
                StreamScenario.Run(parent, options, report);
                break;
#endif
            case "checkpoints":
                CheckpointScenarios.Run(parent, options, report);
                break;
            case "warm":
                await WarmRentScenarios.RunAsync(parent, options, report);
                break;
            case "merge":
                MergeScenarios.Run(parent, options, report);
                break;
            default:
                throw new ArgumentException("Unknown command: " + command + ". Run FollowUp help for the list.");
        }
        return report.Summarize();
    }
}
