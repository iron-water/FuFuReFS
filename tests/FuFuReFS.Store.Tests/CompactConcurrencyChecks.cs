using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS.Store;

/// <summary>Deterministic concurrency and damage regressions for <see cref="CompactWorkspace"/>. Two workspace
/// instances over one directory stand in for two processes, because every gate is a lock file: readers of the
/// committed draft must return while a slow write holds the mutation gate or a collection waits for readers,
/// two copies must overlap, concurrent heads must only ever observe one complete draft, the draft CAS must keep
/// exactly one winner, and every damage of the draft itself must surface as InvalidDataException.</summary>
internal static class CompactConcurrencyChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "base"), Enumerable.Repeat((byte)0x5A, 512).ToArray());
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        var basis = store.Initialize("main", source);
        string directory = Path.Combine(root, "compact");
        var workspace = store.OpenCompactWorkspace("main", basis, directory);
        var peer = store.OpenCompactWorkspace("main", basis, directory);
        var start = workspace.Head();
        Check(start.Changes.Count == 0, "a fresh compact draft is empty");
        var packed = workspace.WriteBatch(start.Revision, new Dictionary<string, ReadOnlyMemory<byte>>
        {
            ["note"] = Encoding.UTF8.GetBytes("committed draft text"),
        });
        Check(packed.Changes is [{ PackId: not null, ExtentId: null }], "a small batch commits one packed draft entry");
        using var initial = new MemoryStream("previous extent"u8.ToArray());
        SlowWriteAndReaders(workspace, peer, workspace.Write(packed.Revision, "slow", initial));
        ConcurrentCopiesAndCollection(workspace);
        ConcurrentHeadDuringReplace(workspace);
        SingleWinnerCas(workspace);
        DamagedDrafts(workspace, directory);
    }

    // A write that blocks inside extent staging holds the mutation gate for as long as the test wants. Every
    // read of the committed draft must still return, and a writer that gives up must be cancelled promptly.
    private static void SlowWriteAndReaders(CompactWorkspace workspace, CompactWorkspace peer, CompactHead packed)
    {
        using var splice = new GateStream(Encoding.UTF8.GetBytes("slow extent content"));
        var write = Task.Run(() => peer.Write(packed.Revision, "slow", splice));
        Check(splice.Entered.Wait(TimeSpan.FromSeconds(10)), "the slow write reaches extent staging under the mutation gate");
        Check(Returns(() => workspace.Head(), out var head) && head!.Revision == packed.Revision &&
            head.Changes is [{ Path: "note" }, { Path: "slow" }], "Head returns the committed draft while a slow write holds the mutation gate");
        using (var copy = new MemoryStream())
        {
            Check(Runs(() => workspace.CopyTo("note", copy)) && Encoding.UTF8.GetString(copy.ToArray()) == "committed draft text",
                "CopyTo reads the committed draft while a slow write holds the mutation gate");
        }
        using (var copy = new MemoryStream())
        {
            Check(Runs(() => workspace.CopyTo("slow", copy)) && Encoding.UTF8.GetString(copy.ToArray()) == "previous extent",
                "a replacement stream does not delay reading its previous immutable extent");
        }
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            Check(Throws<OperationCanceledException>(() => workspace.Head(cancelled.Token)) &&
                Throws<OperationCanceledException>(() => workspace.CopyTo("note", Stream.Null, cancelled.Token)),
                "a cancelled reader is cancelled instead of entering a gate");
        }
        using (var giveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            var clock = Stopwatch.StartNew();
            Check(Throws<OperationCanceledException>(() =>
                    workspace.WriteBatch(packed.Revision, new Dictionary<string, ReadOnlyMemory<byte>> { ["blocked"] = "x"u8.ToArray() }, giveUp.Token)) &&
                clock.Elapsed < TimeSpan.FromSeconds(8), "a writer waiting on the mutation gate is cancelled promptly");
        }
        splice.Release();
        Check(Ends(write, TimeSpan.FromSeconds(30)), "the slow write finishes once its content is released");
        var committed = workspace.Head();
        Check(committed.Revision != packed.Revision && committed.Changes.Select(c => c.Path).Order().SequenceEqual(new[] { "note", "slow" }),
            "the slow write committed a new draft revision without losing the packed entry and without the cancelled writer");
    }

    // While one copy is held inside its destination, every other reader must still enter, and a collection must
    // wait for that copy instead of reclaiming the pack it is reading.
    private static void ConcurrentCopiesAndCollection(CompactWorkspace workspace)
    {
        using var slow = new GateStream(writable: true);
        var first = Task.Run(() => workspace.CopyTo("note", slow));
        Check(slow.Entered.Wait(TimeSpan.FromSeconds(10)), "the first copy reaches its destination under the shared read gate");
        Check(Runs(() => workspace.CopyTo("note", Stream.Null)), "a second copy overlaps the first one");
        Check(Returns(() => workspace.Head(), out _), "Head overlaps an in-flight copy");
        var collect = Task.Run(() => workspace.Collect());
        Check(!Finished(collect, TimeSpan.FromMilliseconds(400)),
            "collection waits for the in-flight copy instead of reclaiming the pack it reads");
        Check(Returns(() => workspace.Head(), out _), "Head is not blocked by a collection waiting for readers");
        Check(Runs(() => workspace.CopyTo("note", Stream.Null)), "a new copy still enters while the collection waits");
        slow.Release();
        Check(Ends(first, TimeSpan.FromSeconds(20)), "the first copy finishes");
        Check(Ends(collect, TimeSpan.FromSeconds(20)), "the collection proceeds once the copy released the read gate");
        using var after = new MemoryStream();
        workspace.CopyTo("note", after);
        Check(Encoding.UTF8.GetString(after.ToArray()) == "committed draft text", "collection kept the live pack of the committed draft");
    }

    // The pointer is replaced atomically and every reader opens it with FileShare.Delete, so writers never fail
    // with a sharing violation and no reader observes a partial draft.
    private static void ConcurrentHeadDuringReplace(CompactWorkspace workspace)
    {
        int stop = 0, reads = 0;
        var failures = new List<string>();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                try
                {
                    var head = workspace.Head();
                    if (head.Changes.Count == 0 || head.Changes.Any(c => c == null || c.Path.Length == 0 || c.Sha256.Length != 64))
                        throw new InvalidDataException("inconsistent draft at " + head.Revision);
                    Interlocked.Increment(ref reads);
                }
                catch (Exception e) { lock (failures) failures.Add(e.GetType().Name + ": " + e.Message); break; }
            }
        })).ToArray();
        string revision = workspace.Head().Revision;
        try
        {
            if (!SpinWait.SpinUntil(() => Volatile.Read(ref reads) > 0, TimeSpan.FromSeconds(10)))
                throw new TimeoutException("No compact draft reader started.");
            for (int n = 0; n < 16; n++)
                revision = workspace.WriteBatch(revision, new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    ["counter"] = Encoding.UTF8.GetBytes("value-" + n),
                }).Revision;
        }
        finally { Volatile.Write(ref stop, 1); }
        Check(Task.WaitAll(readers, TimeSpan.FromSeconds(20)) && reads > 0 && failures.Count == 0,
            "concurrent Head readers observe only complete drafts while the pointer is replaced: " + string.Join("; ", failures));
        var final = workspace.Head();
        Check(final.Revision == revision && final.Changes.Single(c => c.Path == "counter").Length == "value-15".Length,
            "the last replace is the committed draft");
    }

    private static void SingleWinnerCas(CompactWorkspace workspace)
    {
        string revision = workspace.Head().Revision;
        int wins = 0, rejected = 0;
        Parallel.For(0, 4, n =>
        {
            try
            {
                workspace.WriteBatch(revision, new Dictionary<string, ReadOnlyMemory<byte>> { ["race"] = Encoding.UTF8.GetBytes("writer-" + n) });
                Interlocked.Increment(ref wins);
            }
            catch (InvalidOperationException) { Interlocked.Increment(ref rejected); }
        });
        Check(wins == 1 && rejected == 3 && workspace.Head().Changes.Count(c => c.Path == "race") == 1,
            "exactly one concurrent writer wins the draft CAS and the losers leave no trace");
    }

    private static void DamagedDrafts(CompactWorkspace workspace, string directory)
    {
        string pointer = Path.Combine(directory, "draft");
        byte[] good = File.ReadAllBytes(pointer);
        string body = Encoding.UTF8.GetString(good, 32, good.Length - 32);
        var commit = workspace.Head();
        Damaged(workspace, pointer, [], "an empty draft file");
        Damaged(workspace, pointer, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10], "a draft shorter than its digest");
        Damaged(workspace, pointer, Enumerable.Repeat((byte)0x11, 64).ToArray(), "a checksum that does not match its body");
        Damaged(workspace, pointer, Sealed("not json"u8.ToArray()), "a body that is not JSON");
        Damaged(workspace, pointer, Sealed("{\"Format\":\"FuFuReFS.Compact/1\",\"Changes\":["u8.ToArray()), "a truncated JSON body");
        Damaged(workspace, pointer, Sealed("null"u8.ToArray()), "a JSON null body");
        Damaged(workspace, pointer, Sealed(Encoding.UTF8.GetBytes(body.Replace("\"note\"", "\"../note\""))), "a record path that is not canonical");
        File.WriteAllBytes(pointer, good);
        Check(workspace.Head().Revision == commit.Revision, "the intact draft still loads after the damage probes");
    }

    private static void Damaged(CompactWorkspace workspace, string pointer, byte[] content, string label)
    {
        File.WriteAllBytes(pointer, content);
        try
        {
            workspace.Head();
            throw new InvalidOperationException("a damaged draft was accepted: " + label);
        }
        catch (InvalidDataException) { Check(true, "a damaged draft is an InvalidDataException: " + label); }
    }

    // The draft digest covers exactly the JSON body, so a body with a matching digest is the only way to drive
    // the parser and the record checks with arbitrary content.
    private static byte[] Sealed(byte[] body) => [.. SHA256.HashData(body), .. body];

    private static bool Runs(Action action) => Ends(Task.Run(action), TimeSpan.FromSeconds(8));

    private static bool Returns(Func<CompactHead> read, out CompactHead? head)
    {
        var task = Task.Run(read);
        head = Ends(task, TimeSpan.FromSeconds(8)) ? task.Result : null;
        return head != null;
    }

    private static bool Ends(Task task, TimeSpan timeout)
    {
        try { return task.Wait(timeout); }
        catch (AggregateException e) { throw new InvalidOperationException("A compact operation failed: " + e.InnerExceptions[0], e); }
    }

    private static bool Finished(Task task, TimeSpan window)
    {
        try { return task.Wait(window); }
        catch (AggregateException) { return true; }
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    /// <summary>A stream that blocks its first read or write until the check releases it, so an operation is
    /// held inside a gate deterministically instead of by timing.</summary>
    private sealed class GateStream : Stream
    {
        private readonly byte[] payload;
        private readonly ManualResetEventSlim entered = new(false), release = new(false);
        private int position, held = 1;

        internal GateStream(byte[]? payload = null, bool writable = false)
        {
            this.payload = payload ?? [];
            CanWrite = writable;
        }

        internal ManualResetEventSlim Entered => entered;
        internal void Release() => release.Set();

        public override bool CanRead => !CanWrite;
        public override bool CanWrite { get; }
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Hold();
            int read = Math.Min(count, payload.Length - position);
            payload.AsSpan(position, read).CopyTo(buffer.AsSpan(offset, read));
            position += read;
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) => Hold();
        public override void Write(ReadOnlySpan<byte> buffer) => Hold();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private void Hold()
        {
            if (Interlocked.Exchange(ref held, 0) == 0) return;
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("The compact check gate was never released.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { release.Set(); entered.Dispose(); release.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
