using System.Diagnostics;
using FuFuReFS;
using FuFuReFS.Store;

namespace WorkspaceReuse;

internal static class Deferred
{
    internal static async Task<int> Run(string[] args)
    {
        if (args.Length != 3 || !ReFS.Probe(args[0]).SupportsBlockCloning ||
            !int.TryParse(args[1], out int files) || files is < 100 or > 100_000 ||
            !int.TryParse(args[2], out int rounds) || rounds is < 1 or > 10)
            throw new ArgumentException("--deferred <ReFS parent> <files> <rounds>");
        var root = Directory.CreateDirectory(Path.Combine(args[0], "ff-ready-" + Guid.NewGuid().ToString("N"))).FullName;
        string Name(int i) => Path.Combine($"d{i / 100:D4}", $"f{i:D6}");
        try
        {
            var src = Path.Combine(root, "src");
            byte[] bytes = new byte[1024];
            for (int i = 0; i < files; i++)
            {
                string file = Path.Combine(src, Name(i));
                if (i % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                BitConverter.TryWriteBytes(bytes, i);
                File.WriteAllBytes(file, bytes);
            }
            string input = ReFS.CaptureManifest(src, true).RootHash;
            var basis = SnapshotStore.Open(Path.Combine(root, "db"));
            var seed = basis.Initialize("main", src);
            int[] batches = [0, 64, 256, 1024];
            Console.WriteLine("round,files,batch,hot_ms,requested_ms,ready_ms,initial_pending,commit_ms,incremental,hashed,close_ms,verify_ms,wall_ms,verified");
            for (int round = 0; round < rounds; round++)
            for (int lane = 0; lane < batches.Length; lane++)
            {
                int batch = batches[(round + lane) % batches.Length];
                string work = Path.Combine(root, "work");
                var clock = Stopwatch.StartNew();
                double Elapsed() => clock.Elapsed.TotalMilliseconds;
                var store = SnapshotStore.Open(basis.Root);
                using var ws = batch == 0 ? store.Fork(seed, work) : store.ForkDeferred(seed, work,
                    new() { BatchSize = batch, InitialPaths = [Name(0)] });
                int pending = ws.PendingFiles;
                if (BitConverter.ToInt32(File.ReadAllBytes(Path.Combine(work, Name(0)))) != 0) throw new InvalidDataException("Hot file");
                double hot = Elapsed();
                await ws.EnsureMaterializedAsync(Name(files - 1));
                if (!File.ReadAllBytes(Path.Combine(work, Name(files - 1))).SequenceEqual(bytes)) throw new InvalidDataException("Priority file");
                double requested = Elapsed();
                if (await ws.GetExecutionRootAsync() != work || ws.PendingFiles != 0) throw new InvalidDataException("Execution barrier");
                double ready = Elapsed();
                if (ReFS.CaptureManifest(work, true).RootHash != input) throw new InvalidDataException("Full tree");
                double verify = Elapsed() - ready;
                double edit = Elapsed();
                File.AppendAllText(Path.Combine(work, Name(0)), "edit");
                var cp = ws.Checkpoint();
                double commit = Elapsed() - edit;
                double check = Elapsed();
                if (cp.ChangedPaths != 1 || ReFS.CaptureManifest(work, true).RootHash != basis.Manifest(cp.Id).RootHash)
                    throw new InvalidDataException("Checkpoint");
                verify += Elapsed() - check;
                double release = Elapsed();
                ws.Destroy();
                double wall = Elapsed();
                if (Directory.Exists(work)) throw new IOException("Surviving workspace");
                Console.WriteLine($"{round},{files},{batch},{hot:F3},{requested:F3},{ready:F3},{pending},{commit:F3},{cp.Incremental},{cp.HashedFiles},{wall - release:F3},{verify:F3},{wall:F3},True");
            }
            return 0;
        }
        finally { ReFS.DeleteDirectory(root); }
    }
}
