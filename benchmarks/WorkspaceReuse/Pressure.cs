using System.Diagnostics;
using FuFuReFS;
using FuFuReFS.Store;

namespace WorkspaceReuse;

// Hold one workspace while unrelated exact forks churn on its volume. No volume settings are changed.
internal static class Pressure
{
    internal static int Run(string[] args)
    {
        bool after = args.Length == 4 && args[3] == "after";
        if ((!after && args.Length != 3) || !ReFS.Probe(args[0]).SupportsBlockCloning ||
            !int.TryParse(args[1], out int files) || files is < 100 or > 100_000 ||
            !int.TryParse(args[2], out int rounds) || rounds is < 1 or > 100)
            throw new ArgumentException("--pressure <ReFS parent> <files> <sibling cycles> [after]");
        string root = Directory.CreateDirectory(Path.Combine(args[0], "ff-pressure-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            byte[] data = new byte[1024];
            for (int i = 0; i < files; i++)
            {
                string folder = Path.Combine(source, $"d{i / 100}");
                if (i % 100 == 0) Directory.CreateDirectory(folder);
                BitConverter.TryWriteBytes(data, i);
                File.WriteAllBytes(Path.Combine(folder, $"f{i}"), data);
            }
            var store = SnapshotStore.Open(Path.Combine(root, "store"));
            var seed = store.Initialize("main", source);
            using var pool = store.EnableWorkspaceReuse("main");
            using var held = store.Fork("main", Path.Combine(root, "held"));
            string file = Path.Combine(held.Root, "d0", "f0");
            var start = ReFS.GetUsnCursor(root);
            var stamp = File.GetLastWriteTimeUtc(file);
            Array.Fill(data, (byte)42);
            File.WriteAllBytes(file, data);
            File.SetLastWriteTimeUtc(file, stamp);
            double Churn()
            {
                long begin = Stopwatch.GetTimestamp();
                for (int i = 0; i < rounds; i++)
                {
                    using var sibling = store.Fork(seed, Path.Combine(root, "other"));
                    sibling.Destroy();
                }
                return Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
            }
            double churn = after ? 0 : Churn();
            var end = ReFS.GetUsnCursor(root);
            var timer = Stopwatch.StartNew();
            var saved = held.Checkpoint();
            double commit = timer.Elapsed.TotalMilliseconds;
            if (saved.ChangedPaths != 1 || store.Manifest(saved.Id).RootHash != ReFS.CaptureManifest(held.Root, true).RootHash)
                throw new InvalidDataException("Missed a same-stamp edit");
            if (after)
            {
                start = ReFS.GetUsnCursor(root);
                churn = Churn();
                end = ReFS.GetUsnCursor(root);
            }
            timer.Restart();
            using var next = held.Refork();
            double handoff = timer.Elapsed.TotalMilliseconds;
            if (next.Current != seed || ReFS.CaptureManifest(next.Root, true).RootHash != store.Manifest(seed).RootHash)
                throw new InvalidDataException("Private edit crossed the lease boundary");
            pool.Dispose();
            next.Destroy();
            Console.WriteLine("files,cycles,delta_bytes,churn_ms,checkpoint_ms,handoff_ms,incremental,records,hashed,reforked,fallback,verified");
            Console.WriteLine($"{files},{rounds},{end.NextUsn - start.NextUsn},{churn:F3},{commit:F3},{handoff:F3}," +
                $"{saved.Incremental},{saved.JournalRecords},{saved.HashedFiles},{pool.Snapshot().Reforked},{saved.FallbackReason?.Replace(',', ';')},True");
            return 0;
        }
        finally { ReFS.DeleteDirectory(root); }
    }
}
