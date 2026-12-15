using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuReFS;
using FuFuReFS.Store;

namespace ReadSidecar;

sealed record Target(string Path, string Sha256, int Bytes);
sealed record ListTarget(string Dir, string[] Names);

/// <summary>Fixture constants shared by the parent and every child process.</summary>
sealed record Plan(string StoreRoot, string SidecarDir, string Branch, string Gen0, string Gen1, string Gen2,
    int Entries, string RootHash, Target Lookup, Target LookupNew, Target LookupWalk, ListTarget List);

sealed record WorkerReport(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("op")] string Op,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("ms")] double Ms,
    [property: JsonPropertyName("content_bytes")] long ContentBytes,
    [property: JsonPropertyName("index_bytes")] long IndexBytes,
    [property: JsonPropertyName("pages")] int Pages,
    [property: JsonPropertyName("items")] int Items,
    [property: JsonPropertyName("root_hash_ms")] double? RootHashMs,
    [property: JsonPropertyName("repeat_ms")] double[] RepeatMs,
    [property: JsonPropertyName("cached_repeat_ms")] double[]? CachedRepeatMs,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("timings")] Dictionary<string, double>? Timings = null);

sealed record BuildReport(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("generation")] string Generation,
    [property: JsonPropertyName("chain")] int Chain,
    [property: JsonPropertyName("chain_bytes")] long ChainBytes,
    [property: JsonPropertyName("tip_bytes")] long TipBytes,
    [property: JsonPropertyName("entries")] int Entries,
    [property: JsonPropertyName("chain_ms")] double ChainMs,
    [property: JsonPropertyName("export_ms")] double ExportMs,
    [property: JsonPropertyName("encode_ms")] double EncodeMs,
    [property: JsonPropertyName("write_ms")] double WriteMs,
    [property: JsonPropertyName("marginal_ms")] double MarginalMs,
    [property: JsonPropertyName("build_ms")] double BuildMs,
    [property: JsonPropertyName("verify_ms")] double VerifyMs,
    [property: JsonPropertyName("sidecar_bytes")] long SidecarBytes,
    [property: JsonPropertyName("root_bytes")] long RootBytes,
    [property: JsonPropertyName("pages")] int Pages,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("path")] string Path);

sealed class OpResult
{
    public double Ms;
    public double? RootHashMs;
    public long ContentBytes;
    public long IndexBytes;
    public int Pages;
    public int Items;
    public byte[]? Content;
    public string[]? Names;
    public Row[]? Rows;
    public TreeEntry[]? Entries;
    public string? RootHash;
    public string? Value;
    public string Status = "ok";
}

/// <summary>One measurement per process. Process start and SnapshotStore.Open stay outside the timed region.</summary>
static class Worker
{
    public static int Run(string[] args)
    {
        string op = args[0], mode = args[1], storeRoot = args[2], sidecarDir = args[3], expectedDir = args[4];
        bool timings = args.Contains("--timings");
        bool warm = args.Contains("--warm");
        bool once = args.Contains("--once");
        var plan = JsonSerializer.Deserialize<Plan>(File.ReadAllText(Path.Combine(expectedDir, "plan.json")))!;
        var expected = StoreSidecar.ParseRows(File.ReadAllBytes(Path.Combine(expectedDir, "expected.jsonl")));
        var store = SnapshotStore.Open(storeRoot, new StoreOptions { CollectTimings = timings });
        if (store.Options.PolicyVersion != "1") throw new InvalidDataException("Expected the default policy version.");
        if (warm)
        {
            // Same process already decoded a generation once. Manifest warms the v2 load path (Brotli, JSON metadata,
            // index and tree code) without filling the store's read cache, and the sidecar warms its own decoder.
            // The timed call still performs a complete index load and verification.
            var warmHead = store.Head(plan.Branch);
            _ = store.Manifest(warmHead);
            if (mode != "v2")
            {
                using var warmIndex = SidecarIndex.TryOpen(storeRoot, sidecarDir, warmHead, store.Options.PolicyVersion, out _);
                if (warmIndex != null) Execute(op, mode, store, storeRoot, sidecarDir, plan, warmIndex);
            }
        }

        var cold = Execute(op, mode, store, storeRoot, sidecarDir, plan, null);
        Verify(op, mode, cold, plan, expected);
        int repeats = once ? 0 : op == "full" ? 3 : 5;
        var repeat = new List<double>();
        for (int i = 0; i < repeats; i++) repeat.Add(Execute(op, mode, store, storeRoot, sidecarDir, plan, null).Ms);
        var cached = new List<double>();
        if (mode != "v2")
        {
            using var index = OpenIndex(store, storeRoot, sidecarDir, plan);
            index.CachePages = true;
            Execute(op, mode, store, storeRoot, sidecarDir, plan, index);
            for (int i = 0; i < repeats; i++) cached.Add(Execute(op, mode, store, storeRoot, sidecarDir, plan, index).Ms);
        }
        var report = new WorkerReport("worker", op, mode, TargetLabel(op, plan, cold), cold.Ms, cold.ContentBytes, cold.IndexBytes,
            cold.Pages, cold.Items, cold.RootHashMs, [.. repeat], cached.Count == 0 ? null : [.. cached], true, cold.Status,
            timings ? store.TakeTimings().ToDictionary(t => t.Phase.ToString(), t => Math.Round(t.WallTime.TotalMilliseconds, 4)) : null);
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }

    private static SidecarIndex OpenIndex(SnapshotStore store, string storeRoot, string sidecarDir, Plan plan) =>
        SidecarIndex.TryOpen(storeRoot, sidecarDir, store.Head(plan.Branch), store.Options.PolicyVersion, out string status)
            ?? throw new InvalidDataException("Sidecar rejected: " + status);

    private static string TargetLabel(string op, Plan plan, OpResult result) => op switch
    {
        "lookup" => plan.Lookup.Path,
        "lookup_new" => plan.LookupNew.Path,
        "lookup_walk" => plan.LookupWalk.Path,
        "list" => plan.List.Dir,
        "head" => plan.Branch,
        _ => "all"
    };

    private static Target TargetOf(string op, Plan plan) => op switch
    {
        "lookup" => plan.Lookup,
        "lookup_new" => plan.LookupNew,
        _ => plan.LookupWalk
    };

    private static OpResult Execute(string op, string mode, SnapshotStore store, string storeRoot, string sidecarDir, Plan plan,
        SidecarIndex? open)
    {
        var timer = Stopwatch.StartNew();
        if (op == "head")
        {
            var id = store.Head(plan.Branch);
            return new OpResult { Ms = timer.Elapsed.TotalMilliseconds, Items = 1, Value = id.Value };
        }
        var head = store.Head(plan.Branch);
        if (mode == "v2")
        {
            if (op == "list")
            {
                var manifest = store.Manifest(head);
                var children = manifest.Entries.Where(e => Fmt.Comparer.Equals(Path.GetDirectoryName(e.RelativePath)!, plan.List.Dir)).ToArray();
                return new OpResult
                {
                    Ms = timer.Elapsed.TotalMilliseconds, Items = children.Length,
                    Names = [.. children.Select(e => Path.GetFileName(e.RelativePath))]
                };
            }
            if (op == "full")
            {
                var manifest = store.Manifest(head);
                double manifestMs = timer.Elapsed.TotalMilliseconds;
                int count = manifest.Entries.Count;
                var hash = Stopwatch.StartNew();
                string rootHash = manifest.RootHash;
                return new OpResult
                {
                    Ms = manifestMs, RootHashMs = hash.Elapsed.TotalMilliseconds, Items = count,
                    Entries = [.. manifest.Entries], RootHash = rootHash
                };
            }
            string path = TargetOf(op, plan).Path;
            using var stream = store.OpenRead(head, path);
            byte[] content = ReadAll(stream);
            return new OpResult { Ms = timer.Elapsed.TotalMilliseconds, ContentBytes = content.Length, Items = 1, Content = content };
        }

        bool owned = open == null;
        string status = "ok";
        SidecarIndex? index = open ?? SidecarIndex.TryOpen(storeRoot, sidecarDir, head, store.Options.PolicyVersion, out status);
        if (index == null) return new OpResult { Ms = timer.Elapsed.TotalMilliseconds, Status = status };
        try
        {
            long bytesBefore = index.BytesRead;
            int pagesBefore = index.PagesRead;
            long IndexBytes() => index.BytesRead - bytesBefore + (owned ? index.RootBytes : 0);
            if (op == "list")
            {
                var rows = index.List(plan.List.Dir);
                return new OpResult
                {
                    Ms = timer.Elapsed.TotalMilliseconds, Items = rows.Length, Rows = rows,
                    IndexBytes = IndexBytes(), Pages = index.PagesRead - pagesBefore
                };
            }
            if (op == "full")
            {
                var rows = index.Scan();
                return new OpResult
                {
                    Ms = timer.Elapsed.TotalMilliseconds, Items = rows.Length, Rows = rows,
                    IndexBytes = IndexBytes(), Pages = index.PagesRead - pagesBefore
                };
            }
            string path = TargetOf(op, plan).Path;
            var row = mode == "sidecar_walk" ? index.FindVerified(path) : index.Find(path);
            if (row == null)
                return new OpResult { Ms = timer.Elapsed.TotalMilliseconds, Status = "not_found", IndexBytes = IndexBytes(), Pages = index.PagesRead - pagesBefore };
            byte[] content = ReadContent(storeRoot, row);
            return new OpResult
            {
                Ms = timer.Elapsed.TotalMilliseconds, ContentBytes = content.Length, Items = 1, Content = content,
                IndexBytes = IndexBytes(), Pages = index.PagesRead - pagesBefore
            };
        }
        finally { if (owned) index.Dispose(); }
    }

    private static void Verify(string op, string mode, OpResult result, Plan plan, Row[] expected)
    {
        if (result.Status != "ok") throw new InvalidDataException($"Unexpected status: {result.Status}");
        if (op == "head")
        {
            if (result.Value != plan.Gen2) throw new InvalidDataException("Branch head mismatch.");
            return;
        }
        if (op == "list")
        {
            var names = result.Names ?? result.Rows?.Select(r => Path.GetFileName(r.Entry.RelativePath)).ToArray() ?? [];
            string[] actual = [.. names.OrderBy(x => x, StringComparer.Ordinal)];
            string[] wanted = [.. plan.List.Names.OrderBy(x => x, StringComparer.Ordinal)];
            if (!actual.SequenceEqual(wanted))
                throw new InvalidDataException($"Directory listing mismatch: actual={string.Join('|', actual)} wanted={string.Join('|', wanted)}");
            return;
        }
        if (op == "full")
        {
            if (mode == "v2")
            {
                if (result.Items != expected.Length || result.RootHash != plan.RootHash)
                    throw new InvalidDataException("v2 manifest count or root hash mismatch.");
                for (int i = 0; i < expected.Length; i++)
                    if (result.Entries![i] != expected[i].Entry) throw new InvalidDataException("v2 entry mismatch: " + expected[i].Entry.RelativePath);
            }
            else
            {
                var rows = result.Rows!;
                if (rows.Length != expected.Length) throw new InvalidDataException("Sidecar entry count mismatch.");
                var wanted = expected.ToDictionary(r => r.Entry.RelativePath, RowText.Of, Fmt.Comparer);
                foreach (var row in rows)
                    if (!wanted.TryGetValue(row.Entry.RelativePath, out string? text) || text != RowText.Of(row))
                        throw new InvalidDataException("Sidecar entry mismatch: " + row.Entry.RelativePath);
            }
            return;
        }
        var target = TargetOf(op, plan);
        byte[] content = result.Content ?? throw new InvalidDataException("No content read.");
        if (content.Length != target.Bytes || Convert.ToHexString(SHA256.HashData(content)) != target.Sha256)
            throw new InvalidDataException("Content mismatch: " + target.Path);
    }

    private static byte[] ReadContent(string storeRoot, Row row)
    {
        string file = StoreSidecar.SourcePath(storeRoot, row);
        Fmt.NoLinks(file);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
        return ReadAll(stream);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

/// <summary>Builds one sidecar in a fresh process so the v2 export is a true cold load.</summary>
static class BuilderRole
{
    public static int Run(string[] args)
    {
        string storeRoot = args[0], sidecarDir = args[1];
        var generation = new GenerationId(args[2]);
        var store = SnapshotStore.Open(storeRoot);
        var timer = Stopwatch.StartNew();
        double Split() { double value = timer.Elapsed.TotalMilliseconds; timer.Restart(); return value; }
        var chain = StoreSidecar.Chain(store, generation);
        double chainMs = Split();
        byte[] jsonl = StoreSidecar.ExportJsonLines(store, generation);
        var rows = StoreSidecar.ParseRows(jsonl);
        double exportMs = Split();
        string format = StoreSidecar.ReadStoreFormat(storeRoot);
        var build = SidecarBuilder.Build(sidecarDir, format, store.Options.PolicyVersion, generation, chain, rows);
        using var index = SidecarIndex.TryOpen(storeRoot, sidecarDir, generation, store.Options.PolicyVersion, out string status)
            ?? throw new InvalidDataException("Sidecar rejected after build: " + status);
        var scanned = index.Scan();
        if (scanned.Length != rows.Length) throw new InvalidDataException("Sidecar entry count changed after reopen.");
        var wanted = rows.ToDictionary(r => r.Entry.RelativePath, RowText.Of, Fmt.Comparer);
        foreach (var row in scanned)
            if (!wanted.TryGetValue(row.Entry.RelativePath, out string? text) || text != RowText.Of(row))
                throw new InvalidDataException("Sidecar entry changed after reopen: " + row.Entry.RelativePath);
        double verifyMs = Split();
        long chainBytes = chain.Sum(c => new FileInfo(Path.Combine(storeRoot, "generations", c.Id, "manifest.bin")).Length);
        var report = new BuildReport("build", generation.Value, chain.Length, chainBytes,
            new FileInfo(Path.Combine(storeRoot, "generations", generation.Value, "manifest.bin")).Length, rows.Length,
            chainMs, exportMs, build.EncodeMs, build.WriteMs, build.EncodeMs + build.WriteMs,
            chainMs + exportMs + build.EncodeMs + build.WriteMs, verifyMs, build.Bytes, build.RootBytes, build.Pages, true, build.Path);
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }
}
