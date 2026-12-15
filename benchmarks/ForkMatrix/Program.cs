using System.Globalization;
using FuFuReFS.ForkMatrix;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length == 0 || args[0] is "help" or "-h" or "--help")
{
    Usage();
    return 0;
}

try
{
    return MatrixCommand.Run(args);
}
catch (Exception exception)
{
    Console.Error.WriteLine("forkmatrix: " + exception.GetType().Name + ": " + exception.Message);
    return 1;
}

static void Usage()
{
    Console.WriteLine("Usage: ForkMatrix <parent> [options]");
    Console.WriteLine();
    Console.WriteLine("Small-scale fork/checkpoint parameter matrix for FuFuReFS.Store. For every candidate");
    Console.WriteLine("concurrency it forks and checkpoints each tree shape in a fresh store, selects the");
    Console.WriteLine("lowest median total, then independently verifies the selected candidate with a");
    Console.WriteLine("fresh source and store. Only existing SnapshotStore.Fork and Workspace.Checkpoint");
    Console.WriteLine("APIs are used. Every run creates <parent>/ff-forkmatrix-<guid> on a ReFS volume with");
    Console.WriteLine("block cloning, prints CSV to stdout and deletes its tree on normal completion.");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --concurrency LIST   fork/checkpoint parallelism candidates (default 1,2,4; range 1..64)");
    Console.WriteLine("  --shapes LIST        tree layouts: flat,wide,deep (default all three)");
    Console.WriteLine("  --repeats N          timed repetitions per shape and concurrency (default 1; range 1..20)");
    Console.WriteLine("  --files N            regular files per tree (default 64; range 1..20000)");
    Console.WriteLine("  --bytes N            bytes per file (default 1024; range 1..1048576)");
    Console.WriteLine("  --keep               keep the isolated data tree for inspection");
    Console.WriteLine();
    Console.WriteLine("Shapes:");
    Console.WriteLine("  flat  all files directly in the root (f000000.dat ...)");
    Console.WriteLine("  wide  10 files per directory (d000\\f000000.dat ...)");
    Console.WriteLine("  deep  3 levels cycling 3/4/5 directories (a0\\b0\\c0\\f000000.dat ...)");
    Console.WriteLine();
    Console.WriteLine("Safety: --files*--bytes must not exceed 1073741824 logical bytes per tree. Each");
    Console.WriteLine("trial uses its own store and workspace; validation runs outside timed sections.");
    Console.WriteLine("Requires .NET 11 and a parent directory on a block-cloning ReFS volume that is not a");
    Console.WriteLine("drive root or repository root. Escaped exceptions and --keep retain the tree path.");
}
