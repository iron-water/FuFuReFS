using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

namespace StoreScale;

// One self-contained round: a fresh store initialized from the shared source tree, the logical
// fork/change/diff path, a cold materialization, a registered reuse-pool round trip, a deferred
// (background) release and finally an independent verification of every output.
internal static class Workload
{
    internal const int FileBytes = 1024;
    internal const int FilesPerDirectory = 100;
    private const int ChangedLabel = 1;

    internal static int DirectoryCount(int files) =>
        (int)((files + (long)FilesPerDirectory - 1) / FilesPerDirectory);

    internal static string RelativeName(int index) =>
        Path.Combine("d" + (index / FilesPerDirectory).ToString(CultureInfo.InvariantCulture),
            "f" + index.ToString(CultureInfo.InvariantCulture));

    internal static string RoundDirectory(string root, int round) =>
        Path.Combine(root, "r" + round.ToString(CultureInfo.InvariantCulture));

    // 16 bytes of ASCII index and label, the remaining bytes stay 'x'. Deterministic for every run.
    internal static void FillPayload(byte[] payload, int index, int label) =>
        Encoding.ASCII.GetBytes($"{index:X8}{label:X8}", payload);

    private static byte[] Payload(int index, int label)
    {
        byte[] payload = new byte[FileBytes];
        Array.Fill(payload, (byte)'x');
        FillPayload(payload, index, label);
        return payload;
    }

    internal static void Populate(string source, int files)
    {
        byte[] payload = new byte[FileBytes];
        Array.Fill(payload, (byte)'x');
        string? created = null;
        for (int i = 0; i < files; i++)
        {
            string name = RelativeName(i);
            string? parent = Path.GetDirectoryName(name);
            if (parent != created)
            {
                Directory.CreateDirectory(Path.Combine(source, parent!));
                created = parent;
            }
            FillPayload(payload, i, 0);
            File.WriteAllBytes(Path.Combine(source, name), payload);
        }
    }

    internal static async Task<Row> RunAsync(int round, string root, string source, string sourceRoot, Metadata meta, StoreOptions options)
    {
        int files = meta.Files;
        int changedIndex = files / 2;
        string changedPath = meta.ChangedPath;
        long logicalBytes = (long)files * FileBytes;
        string roundDir = RoundDirectory(root, round);
        string db = Path.Combine(roundDir, "store");
        string coldDir = Path.Combine(roundDir, "cold");
        string reuseDir = Path.Combine(roundDir, "reuse");
        var wall = Stopwatch.StartNew();
        var timer = new Stopwatch();

        // 1. Fresh store and initialization from the shared source tree.
        timer.Restart();
        var store = SnapshotStore.Open(db, options);
        var seed = store.Initialize("seed", source);
        double initMs = timer.Elapsed.TotalMilliseconds;

        // 2. Logical fork: a persistent branch at the verified seed generation, no physical tree.
        timer.Restart();
        var session = store.CreateLogicalWorkspace("run", seed);
        double branchMs = timer.Elapsed.TotalMilliseconds;
        using var sessionGuard = session;

        // 3. Single-path change through the logical transaction and commit.
        byte[] changedPayload = Payload(changedIndex, ChangedLabel);
        PublishResult published;
        timer.Restart();
        using (var batch = session.BeginChanges())
        {
            batch.Write(changedPath, changedPayload);
            published = batch.Commit();
        }
        double changeMs = timer.Elapsed.TotalMilliseconds;
        if (!published.Published || published.WorkspaceUpdateError != null || published.Plan != null ||
            published.Head == seed || published.Head != session.Head || store.Head("run") != published.Head)
            throw new InvalidDataException($"Round {round}: the single-path commit did not publish a new head.");
        var head = published.Head;

        // 4. Logical diff between the seed and the new head.
        timer.Restart();
        var diff = store.DiffLogical(seed, head);
        double diffMs = timer.Elapsed.TotalMilliseconds;

        // 5. Cold materialization of the branch head into a physical directory.
        timer.Restart();
        var cold = store.Fork("run", coldDir);
        double coldMs = timer.Elapsed.TotalMilliseconds;
        using var coldGuard = cold;

        // 6. Reuse prime: register the capacity-1 pool, fork cold, return the tree to the pool.
        timer.Restart();
        var pool = store.EnableWorkspaceReuse("run");
        var baseline = pool.Snapshot();
        var prime = store.Fork("run", reuseDir);
        prime.Destroy();
        double reusePrimeMs = timer.Elapsed.TotalMilliseconds;
        using var poolGuard = pool;

        // 7. Reuse acquisition: a warm hit when the returned tree was recycled, otherwise a cold fallback.
        timer.Restart();
        var reused = store.Fork("run", reuseDir);
        double reuseMs = timer.Elapsed.TotalMilliseconds;
        using var reusedGuard = reused;
        var counters = pool.Snapshot();
        long adopted = counters.Adopted - baseline.Adopted;
        long recycled = counters.Recycled - baseline.Recycled;
        long recycleMisses = counters.RecycleMisses - baseline.RecycleMisses;
        long coldRents = counters.ColdRents - baseline.ColdRents;
        bool reuseHit = adopted > 0;

        // Independent verification. Excluded from every operation segment and reported as verify_ms.
        timer.Restart();
        string contentDigest = Verify(store, seed, head, sourceRoot, meta, logicalBytes, changedIndex, changedPayload, diff,
            cold, coldDir, reused, reuseDir);
        double verifyMs = timer.Elapsed.TotalMilliseconds;

        // 8. Background release of the cold materialization, in its own columns.
        timer.Restart();
        var receipt = cold.DestroyDeferred();
        double deferredMs = timer.Elapsed.TotalMilliseconds;
        if (Directory.Exists(coldDir)) throw new IOException($"Round {round}: deferred release kept the old path.");

        timer.Restart();
        var reclaimErrors = await store.DrainReclaimsAsync();
        double drainMs = timer.Elapsed.TotalMilliseconds;
        if (reclaimErrors.Count != 0) throw new IOException($"Round {round}: background reclaim failed: " + string.Join(" | ", reclaimErrors));
        if (Directory.Exists(coldDir)) throw new IOException($"Round {round}: cold directory survived the background reclaim.");
        if (receipt.Queued && receipt.LogicalBytes != logicalBytes)
            throw new InvalidDataException($"Round {round}: deferred release counted {receipt.LogicalBytes} bytes for {logicalBytes} bytes of files.");

        // 9. Cleanup of the reuse workspace, its pool and the logical session.
        timer.Restart();
        reused.Destroy();
        pool.Dispose();
        session.Dispose();
        double cleanupMs = timer.Elapsed.TotalMilliseconds;
        if (Directory.Exists(reuseDir)) throw new IOException($"Round {round}: reuse directory survived cleanup.");

        double wallMs = wall.Elapsed.TotalMilliseconds;
        double totalMs = initMs + branchMs + changeMs + diffMs + coldMs + reusePrimeMs + reuseMs + deferredMs + drainMs + cleanupMs;
        return new Row(initMs, branchMs, changeMs, diffMs, coldMs, reusePrimeMs, reuseMs, deferredMs, drainMs, cleanupMs,
            totalMs, verifyMs, wallMs, reuseHit, adopted, recycled, recycleMisses, coldRents,
            receipt.Queued, receipt.LogicalBytes, diff.Count, contentDigest);
    }

    private static string Verify(SnapshotStore store, GenerationId seed, GenerationId head, string sourceRoot, Metadata meta,
        long logicalBytes, int changedIndex, byte[] changedPayload, IReadOnlyList<TreeChange> diff,
        Workspace cold, string coldDir, Workspace reused, string reuseDir)
    {
        int files = meta.Files, dirs = meta.Dirs;
        string changedPath = meta.ChangedPath;
        string expectedChangedSha = Convert.ToHexString(SHA256.HashData(changedPayload));

        // 1. The diff names exactly the single changed file with the expected new digest.
        if (diff.Count != 1 || diff[0].RelativePath != changedPath)
            throw new InvalidDataException("Diff did not report exactly the expected path.");
        var before = diff[0].Before;
        var after = diff[0].After;
        if (before == null || after == null || before.Kind != EntryKind.File || after.Kind != EntryKind.File ||
            before.Length != FileBytes || after.Length != FileBytes || before.RelativePath != changedPath ||
            after.RelativePath != changedPath || before.Sha256 == after.Sha256 || after.Sha256 != expectedChangedSha)
            throw new InvalidDataException("Diff did not describe the expected single-path change.");

        // 2. The initialized generation equals the shared source tree.
        var seedManifest = store.Manifest(seed);
        if (!seedManifest.HashContents || seedManifest.RootHash != sourceRoot || seedManifest.FileCount != files ||
            seedManifest.DirectoryCount != dirs || seedManifest.LinkCount != 0 || seedManifest.LogicalBytes != logicalBytes)
            throw new InvalidDataException("The initialized generation does not match the source tree.");

        // 3. The head generation summary matches the single change and its manifest comparison agrees with Diff.
        var headManifest = store.Manifest(head);
        if (!headManifest.HashContents || headManifest.FileCount != files || headManifest.DirectoryCount != dirs ||
            headManifest.LinkCount != 0 || headManifest.LogicalBytes != logicalBytes ||
            headManifest.RootHash == seedManifest.RootHash)
            throw new InvalidDataException("The head generation summary is wrong.");
        var cross = seedManifest.Compare(headManifest);
        if (cross.Count != 1 || cross[0].RelativePath != changedPath)
            throw new InvalidDataException("Manifest comparison disagrees with the logical diff.");

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] expected = new byte[FileBytes];
        Array.Fill(expected, (byte)'x');
        for (int i = 0; i < files; i++)
        {
            // Every path is re-derived from the deterministic input instead of trusting the store.
            string name = RelativeName(i);
            FillPayload(expected, i, i == changedIndex ? ChangedLabel : 0);
            string sha = Convert.ToHexString(SHA256.HashData(expected));
            var entry = headManifest.GetEntry(name);
            if (entry == null || entry.Kind != EntryKind.File || entry.RelativePath != name ||
                entry.Length != FileBytes || entry.Sha256 != sha)
                throw new InvalidDataException("Unexpected head entry: " + name);
            digest.AppendData(Encoding.ASCII.GetBytes(sha));
        }
        string contentDigest = Convert.ToHexString(digest.GetHashAndReset());

        // 4. The logical read of the changed path returns exactly the committed payload.
        using (var stream = store.OpenRead(head, changedPath))
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);
            if (!copy.ToArray().AsSpan().SequenceEqual(changedPayload))
                throw new InvalidDataException("Logical read differs from the committed payload.");
        }

        // 5. Both materialized trees reproduce the head generation byte for byte.
        foreach (var (workspace, directory, kind) in new[] { (cold, coldDir, "cold"), (reused, reuseDir, "reused") })
        {
            if (workspace.Base != head || workspace.Current != head ||
                !string.Equals(workspace.Root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), StringComparison.Ordinal))
                throw new InvalidDataException($"The {kind} workspace is bound to the wrong generation or directory.");
            var live = ReFS.CaptureManifest(directory, hashContents: true);
            if (live.RootHash != headManifest.RootHash || live.FileCount != files || live.DirectoryCount != dirs ||
                live.LinkCount != 0 || live.LogicalBytes != logicalBytes)
                throw new InvalidDataException($"The {kind} materialization differs from the head generation.");
            if (!File.ReadAllBytes(Path.Combine(directory, changedPath)).AsSpan().SequenceEqual(changedPayload))
                throw new InvalidDataException($"The {kind} materialization has the wrong changed payload.");
        }
        return contentDigest;
    }
}
