using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

namespace WorkspaceReuse;

// Every sample starts with a fresh store instance and a new branch on the shared immutable seed,
// except --arms shared: it performs the same direct transactions as logical, but all shared rows
// (warm-up included) reuse one dedicated SnapshotStore opened lazily inside the first shared row's
// timed preparation. Import, the other four routes and independent verification each use their
// original fresh store instance. Account for every delivery, publish and synchronous retirement.
// Warmup rounds have their own rows.
internal static class LogicalChanges
{
    private const string Usage = "--logical <ReFS parent> [--files 10000] [--bytes 1024] [--dirty 1,10,100] " +
        "[--cycles 3] [--rounds 3] [--warmup 0] [--arms cold,fixed,logical] [--out results.csv]";
    private const string Header = "round,dirty,order,arm,files,bytes,warmup,cycles,mods,publishes," +
        "branch_ms,prepare_ms,first_open_ms,first_edit_publish_ms,next_open_ms,next_edit_publish_ms," +
        "cleanup_ms,total_ms,verify_ms,wall_ms,verify_files,verified,content_sha256,refork_hits";

    internal static int Run(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length % 2 == 0) throw new ArgumentException(Usage);
        int files = 10_000, bytes = 1024, cycles = 3, rounds = 3, warmup = 0;
        int[] dirty = [1, 10, 100];
        string[] arms = ["cold", "fixed", "logical"];
        string? output = null;
        for (int i = 1; i < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--files": files = int.Parse(value); break;
                case "--bytes": bytes = int.Parse(value); break;
                case "--dirty": dirty = value.Split(',', StringSplitOptions.TrimEntries).Select(int.Parse).ToArray(); break;
                case "--cycles": cycles = int.Parse(value); break;
                case "--rounds": rounds = int.Parse(value); break;
                case "--warmup": warmup = int.Parse(value); break;
                case "--arms": arms = value.Split(',', StringSplitOptions.TrimEntries); break;
                case "--out": output = Path.GetFullPath(value); break;
                default: throw new ArgumentException(Usage);
            }
        }
        if (files < 1 || bytes < 16 || cycles < 1 || rounds < 1 || warmup < 0 || dirty.Length == 0 ||
            dirty.Any(d => d < 1 || d > files) || dirty.Distinct().Count() != dirty.Length || arms.Length == 0 ||
            arms.Any(a => a is not ("cold" or "fixed" or "live" or "logical" or "shared")) || arms.Distinct().Count() != arms.Length)
            throw new ArgumentException(Usage);
        if (!ReFS.Probe(args[0]).SupportsBlockCloning) throw new ArgumentException("Supply a ReFS parent");
        if (output != null) Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var csv = output == null ? null : new StreamWriter(new FileStream(output, FileMode.CreateNew, FileAccess.Write));
        void Emit(string row) { Console.WriteLine(row); csv?.WriteLine(row); csv?.Flush(); }
        string root = Directory.CreateDirectory(Path.Combine(args[0], "ff-logical-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
            byte[] payload = new byte[bytes];
            Array.Fill(payload, (byte)'x');
            for (int i = 0; i < files; i++)
            {
                string path = Path.Combine(source, RelativeName(i));
                if (i % 100 == 0) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                FillPayload(payload, i, 0);
                File.WriteAllBytes(path, payload);
            }
            string db = Path.Combine(root, "store");
            var import = Stopwatch.StartNew();
            var seed = SnapshotStore.Open(db).Initialize("seed", source);
            Console.Error.WriteLine($"Shared seed: {import.Elapsed.TotalMilliseconds:F3} ms, files={files}, bytes={bytes}");
            Emit(Header);
            var digests = new Dictionary<int, string>();
            SnapshotStore? sharedStore = null;
            for (int round = -warmup; round < rounds; round++)
            for (int k = 0; k < dirty.Length; k++)
            for (int j = 0; j < arms.Length; j++)
            {
                int d = dirty[k];
                string arm = arms[(int)((j + (long)round + warmup + k) % arms.Length)];
                string branch = $"b-{round}-{d}-{arm}";
                string work = Path.Combine(root, "work");
                var wall = Stopwatch.StartNew();
                var timer = Stopwatch.StartNew();
                double Split() { double ms = timer.Elapsed.TotalMilliseconds; timer.Restart(); return ms; }
                var store = arm == "shared" ? (sharedStore ??= SnapshotStore.Open(db)) : SnapshotStore.Open(db);
                double prepare = Split();
                using var session = store.CreateLogicalWorkspace(branch, seed);
                double branchMs = Split();
                using var pool = arm == "fixed" ? store.EnableWorkspaceReuse(branch) : null;
                prepare += Split();
                double firstOpen = 0, nextOpen = 0, firstEdit = 0, nextEdit = 0, cleanup = 0;
                for (int step = 0; step < cycles; step++)
                {
                    var before = session.Head;
                    using var batch = arm is "logical" or "shared" ? session.BeginChanges() : null;
                    if (arm == "fixed" && step > 0) session.ReforkExecution();
                    else if (batch == null) session.GetExecutionRoot(work);
                    if (step == 0) firstOpen = Split(); else nextOpen += Split();
                    for (int i = 0; i < d; i++)
                    {
                        FillPayload(payload, i, step + 1);
                        if (batch != null) batch.Write(RelativeName(i), payload);
                        else File.WriteAllBytes(Path.Combine(work, RelativeName(i)), payload);
                    }
                    var result = batch?.Commit() ?? session.PublishExecution();
                    if (step == 0) firstEdit = Split(); else nextEdit += Split();
                    if (!result.Published || result.WorkspaceUpdateError != null || result.Head == before || result.Head != session.Head)
                        throw new InvalidDataException($"{arm} failed to publish step {step + 1}.");
                    if (arm == "cold") session.DiscardExecution();
                    cleanup += Split();
                }
                long hits = pool?.Snapshot().Reforked ?? 0;
                pool?.Dispose();
                if (session.ExecutionRoot != null) session.DiscardExecution();
                session.Dispose();
                cleanup += Split();
                double total = wall.Elapsed.TotalMilliseconds;
                if (Directory.Exists(work)) throw new IOException("Execution directory survived cleanup.");
                timer.Restart();
                string digest = Verify(SnapshotStore.Open(db), root, branch, files, d, bytes, cycles);
                if (!digests.TryAdd(d, digest) && digests[d] != digest) throw new InvalidDataException("Divergent results.");
                double verify = timer.Elapsed.TotalMilliseconds;
                Emit($"{round + 1},{d},{j + 1},{arm},{files},{bytes},{round < 0},{cycles},{(long)d * cycles},{cycles}," +
                    $"{branchMs:F3},{prepare:F3},{firstOpen:F3},{firstEdit:F3},{nextOpen:F3},{nextEdit:F3},{cleanup:F3}," +
                    $"{total:F3},{verify:F3},{wall.Elapsed.TotalMilliseconds:F3},{files},True,{digest},{hits}");
            }
            return 0;
        }
        finally { ReFS.DeleteDirectory(root); }
    }

    // UTF-8 compatible with LayerFS file.apply. The caller pre-fills the rest with ASCII x.
    private static void FillPayload(byte[] payload, int index, int label) =>
        Encoding.ASCII.GetBytes($"{index:X8}{label:X8}", payload);

    private static string RelativeName(int i) => Path.Combine($"d{i / 100}", $"f{i}");

    private static string Verify(SnapshotStore store, string root, string branch, int files, int dirty, int bytes, int cycles)
    {
        var head = store.Head(branch);
        using var ws = store.Fork(head, Path.Combine(root, "verify"));
        var actual = ReFS.CaptureManifest(ws.Root, hashContents: true);
        if (actual.RootHash != store.Manifest(head).RootHash || actual.FileCount != files || actual.LinkCount != 0 ||
            actual.DirectoryCount != (files + 99L) / 100 || actual.LogicalBytes != (long)files * bytes)
            throw new InvalidDataException("Published manifest and final files disagree.");
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] expected = new byte[bytes];
        Array.Fill(expected, (byte)'x');
        for (int i = 0; i < files; i++)
        {
            string name = RelativeName(i);
            FillPayload(expected, i, i < dirty ? cycles : 0);
            var entry = actual.GetEntry(name);
            if (entry?.Length != bytes || entry.RelativePath != name || entry.Sha256 != Convert.ToHexString(SHA256.HashData(expected)))
                throw new InvalidDataException($"Unexpected file: {name}");
            digest.AppendData(Encoding.ASCII.GetBytes(entry.Sha256));
        }
        ws.Destroy();
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}
