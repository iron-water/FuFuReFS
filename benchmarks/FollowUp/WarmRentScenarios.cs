using System.Diagnostics;
using System.Globalization;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.FollowUp;

/// <summary>Publishes repeatedly, then compares warm-pool rents with direct fork rents at the same head.</summary>
internal static class WarmRentScenarios
{
    public static async Task RunAsync(string parent, Options options, Report report)
    {
        const string command = "warm";
        options.Allow("files", "publishes", "rents-per-publish", "warm-every", "warm-capacity",
            "warm-concurrency", "queue-limit", "verify-files", "interval-ms", "keep");
        int interval = options.Range("interval-ms", 0, 0, 60000);
        int files = options.Range("files", 200, 1, 1_000_000);
        int publishes = options.Range("publishes", 6, 1, 1000);
        int rents = options.Range("rents-per-publish", 1, 1, 16);
        int warmEvery = options.Range("warm-every", 2, 1, 1000);
        int capacity = options.Range("warm-capacity", 1, 0, 16);
        int concurrency = options.Range("warm-concurrency", 1, 1, 8);
        int queue = options.Range("queue-limit", 4, 0, 64);
        int verifyFiles = options.Range("verify-files", 3, 0, 100);

        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        var seed = Data.Seed(source, files);
        report.Info(command, "build", SupportInfo.Build());
        report.Info(command, "volume", SupportInfo.Volume(ReFS.Probe(sandbox.Root)));
        report.Info(command, "seed", "files=" + files.ToString(CultureInfo.InvariantCulture) +
            ";sha256=" + seed.Digest);

        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var head = store.Initialize("main", source);
            report.Check(command, "initialize", head.ToString().Length > 0, head.ToString());
            string seedVerify = Verify.Sample(store, head, source, 3, store.Manifest(head),
                Data.Relative(0), Data.Relative(files - 1),
                Data.RenameRelative(0), Data.RenameRelative(Data.RenameFiles - 1));
            report.Check(command, "seed", seedVerify.Length == 0,
                seedVerify.Length == 0 ? "sha256=" + seed.Digest : seedVerify);
            var warmPool = new WarmPool(store, "main", new WarmPoolOptions
            {
                Directory = sandbox.PathOf("pool-warm"),
                Capacity = capacity,
                MaxConcurrency = concurrency,
                QueueLimit = queue
            });
            var directPool = new WarmPool(store, "main", new WarmPoolOptions { Enabled = false });
            try
            {
                var warmLatencies = new List<double>();
                var warmColdLatencies = new List<double>();
                var directLatencies = new List<double>();
                int adopted = 0;
                int cold = 0;
                int directRents = 0;
                int totalRents = publishes * rents;
                bool aborted = false;
                var tree = store.Manifest(head);
                var treeHead = head;
                var schedule = Stopwatch.StartNew();
                for (int round = 0; round < publishes; round++)
                {
                    var previous = head;
                    string publisherRoot = sandbox.PathOf("publisher-" + round.ToString(CultureInfo.InvariantCulture));
                    var publisher = store.Fork(previous, publisherRoot);
                    try
                    {
                        Data.Write(publisher.Root, 0, round + 2);
                        var checkpoint = publisher.Checkpoint();
                        if (round == 0) schedule.Restart();
                        var wait = interval * round - schedule.Elapsed.TotalMilliseconds;
                        if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                        var startMs = schedule.Elapsed.TotalMilliseconds;
                        var (publishMs, published) = Timed.Measure(() => store.Publish(publisher, "main", previous));
                        if (!published.Published)
                        {
                            report.Measure(command, "publish", "r" + round.ToString(CultureInfo.InvariantCulture),
                                publishMs, false, null, "published=false;head=" + published.Head);
                            aborted = true;
                            break;
                        }
                        head = published.Head;
                        report.Time(command, "publish", "r" + round.ToString(CultureInfo.InvariantCulture), publishMs, files,
                            "head=" + head + ";startMs=" + startMs.ToString("F2", CultureInfo.InvariantCulture) +
                            ";checkpointChanged=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                            ";incremental=" + checkpoint.Incremental.ToString(CultureInfo.InvariantCulture) +
                            ";journalRecords=" + checkpoint.JournalRecords.ToString(CultureInfo.InvariantCulture));
                        if (treeHead != head)
                        {
                            tree = store.Manifest(head);
                            treeHead = head;
                        }
                    }
                    finally
                    {
                        string cleanup = Workspaces.Close(publisher);
                        if (cleanup.Length > 0) report.Check(command, "publisher-cleanup", false, cleanup);
                    }

                    for (int rent = 0; rent < rents; rent++)
                    {
                        string label = "r" + round.ToString(CultureInfo.InvariantCulture) + "-" +
                            rent.ToString(CultureInfo.InvariantCulture);

                        // Direct fork first, so background warming from the previous rent does not overlap this sample as much.
                        string directRoot = sandbox.PathOf("direct-" + label);
                        long directStart = Stopwatch.GetTimestamp();
                        var directLease = await directPool.RentAsync(directRoot, preferWarm: false);
                        double directMs = Stopwatch.GetElapsedTime(directStart).TotalMilliseconds;
                        directLatencies.Add(directMs);
                        directRents++;
                        string directVerify = Verify.Sample(store, head, directLease.Destination, verifyFiles, tree);
                        bool directBase = directLease.Base == head;
                        var directSnapshot = directPool.Snapshot();
                        report.Measure(command, "rent", "direct-" + label, directMs,
                            directBase && directVerify.Length == 0, 1,
                            "fromWarm=" + directLease.FromWarmPool.ToString(CultureInfo.InvariantCulture) +
                            ";base=" + directLease.Base +
                            ";baseOk=" + directBase.ToString(CultureInfo.InvariantCulture) +
                            ";coldRents=" + directSnapshot.ColdRents.ToString(CultureInfo.InvariantCulture) +
                            ";verify=" + (directVerify.Length == 0 ? "ok" : directVerify));
                        string directCleanup = Workspaces.CloseLease(directLease);
                        if (directCleanup.Length > 0) report.Check(command, "lease-cleanup", false, directCleanup);

                        bool prewarm = round % warmEvery == 0;
                        if (prewarm && capacity > 0)
                        {
                            long warmStart = Stopwatch.GetTimestamp();
                            var warmBuild = await warmPool.WarmAsync(capacity);
                            double warmMs = Stopwatch.GetElapsedTime(warmStart).TotalMilliseconds;
                            report.Measure(command, "warm-build", label, warmMs, warmBuild.Completed, warmBuild.Built,
                                "skipped=" + warmBuild.Skipped.ToString(CultureInfo.InvariantCulture) +
                                ";reason=" + (warmBuild.Reason ?? "-") +
                                ";evicted=" + warmBuild.Evicted.ToString(CultureInfo.InvariantCulture) +
                                ";ready=" + warmBuild.Ready.ToString(CultureInfo.InvariantCulture) +
                                ";head=" + head);
                        }
                        else if (prewarm)
                        {
                            report.Info(command, "warm-build", label + " skipped capacity=0");
                        }

                        long coldBefore = warmPool.Snapshot().ColdRents;
                        string warmRoot = sandbox.PathOf("warm-" + label);
                        long warmStartRent = Stopwatch.GetTimestamp();
                        var lease = await warmPool.RentAsync(warmRoot);
                        double warmRentMs = Stopwatch.GetElapsedTime(warmStartRent).TotalMilliseconds;
                        var snapshot = warmPool.Snapshot();
                        string verify = Verify.Sample(store, head, lease.Destination, verifyFiles, tree);
                        bool baseOk = lease.Base == head;
                        bool counterOk = snapshot.ColdRents >= coldBefore;
                        if (lease.FromWarmPool) { adopted++; warmLatencies.Add(warmRentMs); }
                        else { cold++; warmColdLatencies.Add(warmRentMs); }
                        report.Measure(command, "rent", "warm-" + label, warmRentMs,
                            baseOk && counterOk && verify.Length == 0, 1,
                            "fromWarm=" + lease.FromWarmPool.ToString(CultureInfo.InvariantCulture) +
                            ";base=" + lease.Base +
                            ";baseOk=" + baseOk.ToString(CultureInfo.InvariantCulture) +
                            ";coldRents=" + snapshot.ColdRents.ToString(CultureInfo.InvariantCulture) +
                            ";adopted=" + snapshot.Adopted.ToString(CultureInfo.InvariantCulture) +
                            ";built=" + snapshot.Built.ToString(CultureInfo.InvariantCulture) +
                            ";evicted=" + snapshot.Evicted.ToString(CultureInfo.InvariantCulture) +
                            ";ready=" + snapshot.Ready.ToString(CultureInfo.InvariantCulture) +
                            ";queueRejected=" + snapshot.QueueRejected.ToString(CultureInfo.InvariantCulture) +
                            ";verify=" + (verify.Length == 0 ? "ok" : verify));
                        string cleanup = Workspaces.CloseLease(lease);
                        if (cleanup.Length > 0) report.Check(command, "lease-cleanup", false, cleanup);
                    }
                }

                var warmFinal = warmPool.Snapshot();
                var directFinal = directPool.Snapshot();
                int warmRents = adopted + cold;
                bool counts = !aborted && warmRents == totalRents && warmFinal.Adopted == adopted &&
                    warmFinal.ColdRents == cold && directFinal.ColdRents == directRents;
                string summary = "publishes=" + publishes.ToString(CultureInfo.InvariantCulture) +
                    ";rentsPerPublish=" + rents.ToString(CultureInfo.InvariantCulture) +
                    ";totalRents=" + totalRents.ToString(CultureInfo.InvariantCulture) +
                    ";warmAdopted=" + adopted.ToString(CultureInfo.InvariantCulture) +
                    ";warmCold=" + cold.ToString(CultureInfo.InvariantCulture) +
                    ";coldRatio=" + Ratio(cold, warmRents).ToString("F3", CultureInfo.InvariantCulture) +
                    ";counterCold=" + warmFinal.ColdRents.ToString(CultureInfo.InvariantCulture) +
                    ";counterAdopted=" + warmFinal.Adopted.ToString(CultureInfo.InvariantCulture) +
#if STREAM_MERGE
                    ";advanced=" + warmFinal.Advanced + ";advanceFailed=" + warmFinal.AdvanceFailed +
#endif
                    ";intervalMs=" + interval +
                    ";built=" + warmFinal.Built.ToString(CultureInfo.InvariantCulture) +
                    ";evicted=" + warmFinal.Evicted.ToString(CultureInfo.InvariantCulture) +
                    ";queueRejected=" + warmFinal.QueueRejected.ToString(CultureInfo.InvariantCulture) +
                    ";directRents=" + directRents.ToString(CultureInfo.InvariantCulture) +
                    ";avgWarmMs=" + Average(warmLatencies).ToString("F3", CultureInfo.InvariantCulture) +
                    ";p50WarmMs=" + Percentile(warmLatencies, 0.5).ToString("F3", CultureInfo.InvariantCulture) +
                    ";avgWarmColdMs=" + Average(warmColdLatencies).ToString("F3", CultureInfo.InvariantCulture) +
                    ";p50WarmColdMs=" + Percentile(warmColdLatencies, 0.5).ToString("F3", CultureInfo.InvariantCulture) +
                    ";avgDirectMs=" + Average(directLatencies).ToString("F3", CultureInfo.InvariantCulture) +
                    ";p50DirectMs=" + Percentile(directLatencies, 0.5).ToString("F3", CultureInfo.InvariantCulture) +
                    ";head=" + head;
                report.Info(command, "summary", summary);
                report.Check(command, "counters", counts, summary);
                report.Check(command, "head", store.Head("main") == head, "head=" + head);
            }
            finally
            {
                warmPool.Dispose();
                directPool.Dispose();
            }
        }
        finally
        {
            string release = Workspaces.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }

    private static double Ratio(int part, int total) => total == 0 ? 0 : (double)part / total;

    private static double Average(List<double> values) => values.Count == 0 ? 0 : values.Average();

    private static double Percentile(List<double> values, double fraction)
    {
        if (values.Count == 0) return 0;
        double[] sorted = values.OrderBy(value => value).ToArray();
        int index = (int)Math.Round((sorted.Length - 1) * fraction, MidpointRounding.AwayFromZero);
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
