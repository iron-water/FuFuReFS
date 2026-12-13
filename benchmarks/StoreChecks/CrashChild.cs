using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>Child publisher for the crash command: initialize once, then publish rounds until the parent kills it.</summary>
internal static class CrashChild
{
    public static int Run(string[] args)
    {
        if (args.Length != 6)
        {
            Console.Error.WriteLine("usage: __publish-child <storeRoot> <source> <branch> <files> <readyFile>");
            return 64;
        }
        string storeRoot = args[1];
        string source = args[2];
        string branch = args[3];
        int files = int.Parse(args[4], CultureInfo.InvariantCulture);
        string ready = args[5];
        string work = Path.Combine(Path.GetDirectoryName(storeRoot) ?? ".", "work");
        Directory.CreateDirectory(work);
        var store = SnapshotStore.Open(storeRoot);
        try
        {
            store.Initialize(branch, source);
            File.WriteAllText(ready, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            for (int round = 0; ; round++)
            {
                try
                {
                    var head = store.Head(branch);
                    var workspace = store.Fork(branch, Path.Combine(work, "ws-" + round.ToString(CultureInfo.InvariantCulture)));
                    try
                    {
                        for (int index = 0; index < files; index++) Data.Write(workspace.Root, index, round + 1);
                        workspace.Checkpoint();
                        store.Publish(workspace, branch, head);
                    }
                    finally
                    {
                        Workspaces.Close(workspace, true);
                    }
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine("round " + round.ToString(CultureInfo.InvariantCulture) + ": " +
                        exception.GetType().Name + ": " + exception.Message);
                    Thread.Sleep(5);
                }
            }
        }
        finally
        {
            StoreRelease.Release(store);
        }
    }
}
