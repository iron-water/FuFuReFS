#if STREAM_MERGE
using System.Diagnostics;
using System.Security.Cryptography;
using FuFuReFS.Store;

namespace FuFuReFS.FollowUp;

internal static class StreamScenario
{
    internal static void Run(string parent, Options options, Report report)
    {
        options.Allow("mib", "keep");
        int mib = options.Range("mib", 1, 1, 1024);
        using var box = Sandbox.Create(parent, "stream", options.Flag("keep"));
        string source = box.CreatedDirectory("source");
        byte[] chunk = new byte[64 * 1024];
        void Fill(string root, byte value)
        {
            Array.Fill(chunk, value);
            using var stream = File.Create(Path.Combine(root, "sample.txt"));
            for (int n = 0; n < mib * 16; n++) stream.Write(chunk);
        }
        Fill(source, 65);
        var store = SnapshotStore.Open(box.PathOf("store"));
        var seed = store.Initialize("master", source);
        using var a = store.Fork(seed, box.PathOf("a"));
        using var b = store.Fork(seed, box.PathOf("b"));
        Fill(a.Root, 66); Fill(b.Root, 67);
        var ours = a.Checkpoint().Id;
        var head = b.Checkpoint().Id;
        if (!store.Publish(b, "master", seed).Published) throw new InvalidOperationException("Seed publish failed.");
        var rules = new MergeRules().Add("**", MergeStrategy.ContentMerge);
        int calls = 0;
        rules.ContentMerger = input =>
        {
            calls++;
            input.Base!.CopyTo(Stream.Null); input.Theirs.CopyTo(Stream.Null); input.Ours.CopyTo(input.Output);
            return MergeOutput.Written;
        };
        rules.MaxContentBytes = mib * 1048576L - 1;
        var (refusedMs, refused) = Timed.Measure(() => store.Publish(a, "master", head, rules));
        report.Measure("stream", "publish", "over-limit", refusedMs, !refused.Published && refused.Plan?.ConflictCount == 1 && calls == 0);
        rules.MaxContentBytes++;
        using var process = Process.GetCurrentProcess();
        GC.Collect();
        long initial = process.WorkingSet64;
        long allocated = GC.GetTotalAllocatedBytes(true);
        var (ms, result) = Timed.Measure(() => store.Publish(a, "master", head, rules));
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        process.Refresh();
        long peak = process.PeakWorkingSet64;
        using var input = store.OpenRead(ours, "sample.txt");
        using var output = store.OpenRead(result.Head, "sample.txt");
        bool matches = SHA256.HashData(input).SequenceEqual(SHA256.HashData(output));
        report.Measure("stream", "publish", "streamed", ms, result.Published && matches && calls == 1, mib,
            $"eachMiB={mib};processPeakBytes={peak};beforePublishBytes={initial};publishAllocatedBytes={allocated}");
        box.Complete = true;
    }
}
#endif
