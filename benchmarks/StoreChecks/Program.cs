using System.Globalization;
using FuFuReFS.Store.Checks;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
{
    Usage();
    return 0;
}

try
{
    if (args[0] == "__publish-child") return CrashChild.Run(args);
    return Commands.Run(args);
}
catch (Exception exception)
{
    Console.Error.WriteLine("store-checks: " + exception.GetType().Name + ": " + exception.Message);
    return 1;
}

static void Usage()
{
    Console.WriteLine("Usage: StoreChecks <command> <parent> [options]");
    Console.WriteLine();
    Console.WriteLine("Independent acceptance checks for FuFuReFS.Store. Every command creates its own");
    Console.WriteLine("<parent>/ff-storechecks-<command>-<guid> tree, never runs a large workload by default");
    Console.WriteLine("and deletes its tree on completion (failures and --keep retain it for inspection).");
    Console.WriteLine();
    Console.WriteLine("  smoke        initialize, fork, checkpoint, publish, stale publish, restore, GC, reopen");
    Console.WriteLine("  publish      concurrent branch publication, Compare-And-Swap exclusivity");
    Console.WriteLine("  crash        kill a publishing child process, then inspect Head and content");
    Console.WriteLine("  checkpoint   incremental checkpoint curve over --steps deltas of --delta files");
    Console.WriteLine("  create       fork/destroy/branch curve across a parallelism list");
    Console.WriteLine("  lease        workspace leases competing with concurrent garbage collection");
    Console.WriteLine();
    Console.WriteLine("Options (low defaults, per command):");
    Console.WriteLine("  --files N          base file count (smoke 8, publish 8, crash 16, checkpoint 100, create 4, lease 8)");
    Console.WriteLine("  --rounds N         publish rounds (default 2)");
    Console.WriteLine("  --workers N        concurrent publishers (default 4)");
    Console.WriteLine("  --steps N          checkpoint curve steps (default 10)");
    Console.WriteLine("  --delta N          changed files per checkpoint step (default 10)");
    Console.WriteLine("  --levels 1,2,4     fork parallelism list (default 1,2,4)");
    Console.WriteLine("  --per-level N      forks per level (default 4)");
    Console.WriteLine("  --cycles N         lease churn cycles per worker (default 2)");
    Console.WriteLine("  --trials N         crash trials (default 2)");
    Console.WriteLine("  --delay MS         crash kill delay per trial (default 200, grows 150 per trial)");
    Console.WriteLine("  --keep             keep the isolated data tree");
}

internal static class Commands
{
    public static int Run(string[] args)
    {
        string command = args[0];
        if (args.Length < 2)
            throw new ArgumentException("Missing parent directory. Usage: StoreChecks " + command + " <parent> [options]");
        string parent = Path.GetFullPath(args[1]);
        var options = Options.Parse(args[2..]);
        var report = new Report();
        switch (command)
        {
            case "smoke": Smoke.Run(parent, options, report); break;
            case "publish": PublishChecks.Run(parent, options, report); break;
            case "crash": CrashChecks.Run(parent, options, report); break;
            case "checkpoint": CheckpointChecks.Run(parent, options, report); break;
            case "create": CreateChecks.Run(parent, options, report); break;
            case "lease": LeaseChecks.Run(parent, options, report); break;
            default: throw new ArgumentException("Unknown command: " + command + ". Run StoreChecks help for the list.");
        }
        return report.Summarize();
    }
}
