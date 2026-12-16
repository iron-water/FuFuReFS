using System.Collections.Concurrent;
using System.Security.Cryptography;
using FuFuReFS.Store;

internal static class ExtentChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Extent store: " + label);
        Console.WriteLine("PASS extent store: " + label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { Console.WriteLine("PASS extent store: " + label); return; }
        throw new InvalidOperationException("Extent store: " + label);
    }

    private static byte[] Bytes(int count, uint x)
    {
        var data = new byte[count];
        for (int i = 0; i < count; i++) { x ^= x << 13; x ^= x >> 17; x ^= x << 5; data[i] = (byte)x; }
        return data;
    }

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string Flip(string hex) => (hex[0] == '0' ? '1' : '0') + hex[1..];

    private static bool Same(ExtentFile a, ExtentFile b) =>
        a.FileId == b.FileId && a.Sha256 == b.Sha256 && a.Length == b.Length && a.ManifestId == b.ManifestId && a.Extents == b.Extents;

    private static byte[] Read(ExtentStore store, string fileId)
    {
        using var output = new MemoryStream();
        store.CopyTo(fileId, output);
        return output.ToArray();
    }

    private static byte[] Read(ExtentStore store, ExtentFile file)
    {
        using var output = new MemoryStream();
        store.CopyTo(file, output);
        return output.ToArray();
    }

    private static byte[] Range(ExtentStore store, string fileId, long offset, long count)
    {
        using var output = new MemoryStream();
        if (store.ReadRange(fileId, offset, count, output) != count) throw new InvalidOperationException("Extent store: range count");
        return output.ToArray();
    }

    private static byte[] Range(ExtentStore store, ExtentFile file, long offset, long count)
    {
        using var output = new MemoryStream();
        if (store.ReadRange(file, offset, count, output) != count) throw new InvalidOperationException("Extent store: range count");
        return output.ToArray();
    }

    private static int Files(string root, string area) =>
        Directory.EnumerateFiles(Path.Combine(root, area), "*", SearchOption.AllDirectories).Count();

    private sealed class ShortStream(byte[] data, int limit) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, limit), data.Length - position);
            Buffer.BlockCopy(data, position, buffer, offset, take);
            position += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static void Run(string root)
    {
        Directory.CreateDirectory(root);
        string mainRoot = Path.Combine(root, "main");
        var store = new ExtentStore(mainRoot, new ExtentOptions { ExtentBytes = 512 << 10 });
        Check(!typeof(IDisposable).IsAssignableFrom(store.GetType()), "not disposable");
        Throws<ArgumentOutOfRangeException>(
            () => new ExtentStore(Path.Combine(root, "invalid"), new ExtentOptions { ExtentBytes = 0 }), "non-positive extent size rejected");
        var defaults = new ExtentStore(Path.Combine(root, "defaults"));
        var firstSmall = defaults.Put("only", new MemoryStream(Bytes(1000, 7)));
        Check(firstSmall.Extents == 1 && defaults.Verify("only").Sha256 == firstSmall.Sha256 && Read(defaults, "only").Length == 1000,
            "default extent options");

        Throws<InvalidDataException>(() => new ChunkStore(defaults.Root), "chunk collector cannot open extent roots");
        Check(Read(new ExtentStore(defaults.Root), "only").AsSpan().SequenceEqual(Bytes(1000, 7)),
            "extent still readable after incompatible open");
        string standalone = Path.Combine(root, "standalone");
        var receipt = new ChunkStore(standalone).Put(new MemoryStream(Bytes(1000, 8)));
        Throws<InvalidDataException>(() => new ExtentStore(standalone), "extent collector cannot open standalone chunks");
        using (var replay = new MemoryStream())
        {
            new ChunkStore(standalone).CopyTo(receipt, replay);
            Check(replay.ToArray().AsSpan().SequenceEqual(Bytes(1000, 8)), "standalone receipt survives incompatible open");
        }

        var empty = store.Put("empty", new MemoryStream());
        Check(empty.Length == 0 && empty.Extents == 0 && empty.NewBytes == 0 && empty.Sha256 == Digest([]) &&
            Same(store.Get("empty"), empty) && Read(store, "empty").Length == 0 && Range(store, "empty", 0, 0).Length == 0 &&
            store.Verify("empty").Sha256 == empty.Sha256, "empty file");

        byte[] v1 = Bytes(3 << 20, 0xC0FFEE);
        var f1 = store.Put("doc", new MemoryStream(v1));
        Check(f1.FileId == "doc" && f1.Length == v1.Length && f1.Sha256 == Digest(v1) && f1.Extents == 6 &&
            f1.NewBytes == v1.Length, "put 3 MiB payload in 6 extents");
        Check(Read(store, "doc").AsSpan().SequenceEqual(v1), "copy 3 MiB payload");
        var manifest1 = store.Manifest(f1.ManifestId);
        Check(manifest1.ManifestId == f1.ManifestId && manifest1.Sha256 == f1.Sha256 && manifest1.Length == v1.Length &&
            manifest1.Spans.Count == 6 && manifest1.Spans.Sum(s => s.Length) == v1.Length &&
            manifest1.Spans.All(s => s.FirstChunk == 0 && s.ChunkCount > 0 && s.Length > 0 && s.Length <= 512 << 10) &&
            manifest1.Spans.Select(s => s.Recipe).Distinct().Count() == 6, "content addressed manifest of 6 extents");
        Check(Same(store.Verify("doc"), f1) && Same(store.Find("doc")!, f1), "verified root");

        Check(Range(store, "doc", 1000, 5000).AsSpan().SequenceEqual(v1.AsSpan(1000, 5000)), "range inside one extent");
        long edge = (512 << 10) - 100;
        Check(Range(store, "doc", edge, 300).AsSpan().SequenceEqual(v1.AsSpan((int)edge, 300)), "range across an extent boundary");
        Check(Range(store, "doc", v1.Length - 1000, 1000).AsSpan().SequenceEqual(v1.AsSpan(v1.Length - 1000, 1000)), "range at end of file");
        Check(Range(store, "doc", 0, v1.Length).AsSpan().SequenceEqual(v1) && Range(store, "doc", v1.Length, 0).Length == 0, "whole and empty ranges");
        Check(Range(store, f1, 100, 500).AsSpan().SequenceEqual(v1.AsSpan(100, 500)), "range through an earlier root");
        Throws<ArgumentOutOfRangeException>(() => store.ReadRange("doc", 1, v1.Length, new MemoryStream()), "range beyond end rejected");
        Throws<ArgumentOutOfRangeException>(() => store.ReadRange("doc", -1, 1, new MemoryStream()), "negative range rejected");

        var repeat = store.Put("doc-copy", new MemoryStream(v1));
        Check(repeat.NewBytes == 0 && repeat.ManifestId == f1.ManifestId && repeat.Extents == 6, "repeat put reuses objects");
        var reopened = new ExtentStore(mainRoot, new ExtentOptions { ExtentBytes = 512 << 10 });
        Check(Same(reopened.Get("doc"), f1) && Read(reopened, "doc").AsSpan().SequenceEqual(v1), "reopened store resolves roots");
        var again = reopened.Put("doc-second", new MemoryStream(v1));
        Check(again.NewBytes == 0 && again.ManifestId == f1.ManifestId, "reopened store reuses objects");
        var streamed = store.Put("doc-short", new ShortStream(v1, 257));
        Check(streamed.Length == v1.Length && streamed.Sha256 == Digest(v1) && streamed.ManifestId == f1.ManifestId &&
            streamed.NewBytes == 0, "short non-seekable input");
        var odd = store.Put("weird/id: with spaces", new MemoryStream(Bytes(100, 9)));
        Check(Read(store, "weird/id: with spaces").AsSpan().SequenceEqual(Bytes(100, 9)) && odd.Extents == 1, "arbitrary file identifier");

        // A local replacement chunks only the new bytes and the two chunks broken by the cut.
        byte[] patch = Bytes(64, 0x5151);
        int cut = (1 << 20) + 12345;
        byte[] v2 = [.. v1[..cut], .. patch, .. v1[(cut + 64)..]];
        var f2 = store.ReplaceRange("doc", cut, 64, new MemoryStream(patch));
        Check(f2.Length == v1.Length && f2.Sha256 == Digest(v2) && f2.NewBytes > 0 && f2.NewBytes <= (1 << 20) + 64,
            "local replacement chunks only new and broken bytes");
        Check(Read(store, "doc").AsSpan().SequenceEqual(v2) && Same(store.Verify("doc"), f2), "replaced file reads back");
        var manifest2 = store.Manifest(f2.ManifestId);
        var oldByRecipe = manifest1.Spans.ToDictionary(s => s.Recipe);
        Check(manifest2.Spans.Where(s => oldByRecipe.ContainsKey(s.Recipe)).All(s =>
            { var o = oldByRecipe[s.Recipe]; return s.FirstChunk >= o.FirstChunk && s.FirstChunk + s.ChunkCount <= o.FirstChunk + o.ChunkCount && s.Length <= o.Length; }),
            "retained extents stay slices of stored recipes");
        Check(manifest1.Spans.Where((_, i) => i != 2).All(s => manifest2.Spans.Contains(s)), "extents away from the cut are reused unchanged");
        int fresh = manifest2.Spans.Count(s => !oldByRecipe.ContainsKey(s.Recipe));
        Check(fresh is >= 1 and <= 3, "only the replacement bytes form fresh extents");
        Check(Read(store, f1).AsSpan().SequenceEqual(v1) && store.Manifest(f1.ManifestId).Sha256 == f1.Sha256, "earlier root stays readable");

        // Boundary aligned edits: an insert at the start and an append chunk no retained byte.
        var head = store.Put("head", new MemoryStream(v2));
        var headSpans = store.Manifest(head.ManifestId).Spans;
        Check(head.NewBytes == 0 && head.Sha256 == f2.Sha256 && head.Length == v2.Length, "identical content reuses stored chunks");
        byte[] insert = Bytes(100 << 10, 0xBEEF);
        byte[] v3 = [.. insert, .. v2];
        var h2 = store.ReplaceRange("head", 0, 0, new MemoryStream(insert));
        var m3 = store.Manifest(h2.ManifestId);
        Check(h2.Length == v3.Length && h2.Sha256 == Digest(v3) && h2.NewBytes == insert.Length &&
            m3.Spans.Count == headSpans.Count + 1 && m3.Spans.Skip(1).SequenceEqual(headSpans),
            "insert at start chunks only new bytes and keeps every old extent");
        Check(Read(store, "head").AsSpan().SequenceEqual(v3), "prefixed file reads back");
        byte[] tail = Bytes(300 << 10, 0xCAFE);
        byte[] v4 = [.. v3, .. tail];
        var h3 = store.ReplaceRange("head", v3.Length, 0, new MemoryStream(tail));
        var m4 = store.Manifest(h3.ManifestId);
        Check(h3.Length == v4.Length && h3.Sha256 == Digest(v4) && h3.NewBytes == tail.Length &&
            m4.Spans.Take(m3.Spans.Count).SequenceEqual(m3.Spans), "append chunks only new bytes and keeps old extents");
        Check(Read(store, "head").AsSpan().SequenceEqual(v4), "appended file reads back");

        // A replacement aligned to extent and chunk boundaries writes no chunk at all.
        var d0 = store.Put("drop", new MemoryStream(v1));
        Check(d0.ManifestId == f1.ManifestId, "same content yields the same manifest");
        byte[] v5 = [.. v1[..(512 << 10)], .. v1[(1 << 20)..]];
        var d1 = store.ReplaceRange("drop", 512 << 10, 512 << 10, new MemoryStream());
        var m5 = store.Manifest(d1.ManifestId);
        Check(d1.NewBytes == 0 && d1.Length == v5.Length && d1.Sha256 == Digest(v5) &&
            m5.Spans.SequenceEqual(manifest1.Spans.Where((_, i) => i != 1)), "aligned delete writes no chunk and drops one extent");
        Check(Read(store, "drop").AsSpan().SequenceEqual(v5), "aligned delete reads back");

        // A deletion inside a chunk re-chunks only the fragments next to the cut.
        byte[] v6 = [.. v5[..600_000], .. v5[700_000..]];
        var c1 = store.ReplaceRange("drop", 600_000, 100_000, new MemoryStream());
        Check(c1.Sha256 == Digest(v6) && c1.NewBytes > 0 && c1.NewBytes <= 1 << 20 && Read(store, "drop").AsSpan().SequenceEqual(v6),
            "mid-chunk delete re-chunks only broken fragments");

        // Replacing the whole file matches a fresh put of the same content.
        byte[] whole = Bytes(700 << 10, 0x77);
        var w1 = store.ReplaceRange("drop", 0, v6.Length, new MemoryStream(whole));
        var w2 = store.Put("drop-put", new MemoryStream(whole));
        Check(w1.ManifestId == w2.ManifestId && w1.Sha256 == w2.Sha256 && w1.NewBytes == whole.Length && w2.NewBytes == 0 &&
            Read(store, "drop").AsSpan().SequenceEqual(whole), "whole-file replacement matches a fresh put");

        // Fork publishes a second root for the same manifest; editing it leaves the source untouched.
        var forkSource = store.Put("fork-source", new MemoryStream(v1));
        var forkRoot = store.Fork("fork-source", "fork-branch");
        Check(forkRoot.NewBytes == 0 && forkRoot.FileId == "fork-branch" && forkRoot.Sha256 == forkSource.Sha256 &&
            forkRoot.Length == forkSource.Length && forkRoot.ManifestId == forkSource.ManifestId && forkRoot.Extents == forkSource.Extents,
            "fork shares one manifest");
        byte[] forkPatch = Bytes(32, 0x1357);
        byte[] forkExpected = [.. v1[..1000], .. forkPatch, .. v1[1032..]];
        var forked = store.ReplaceRange("fork-branch", 1000, 32, new MemoryStream(forkPatch));
        Check(forked.Sha256 == Digest(forkExpected) && Read(store, "fork-branch").AsSpan().SequenceEqual(forkExpected) &&
            Same(store.Get("fork-source"), forkSource) && Read(store, "fork-source").AsSpan().SequenceEqual(v1),
            "forked branch edits leave the source unchanged");
        Throws<FileNotFoundException>(() => store.Fork("missing", "fork-target"), "unknown fork source rejected");

        // Argument and root errors.
        Throws<FileNotFoundException>(() => store.Get("missing"), "unknown file rejected");
        Throws<FileNotFoundException>(() => store.CopyTo("missing", new MemoryStream()), "unknown copy rejected");
        Throws<FileNotFoundException>(() => store.ReplaceRange("missing", 0, 0, new MemoryStream()), "unknown replace rejected");
        Throws<ArgumentNullException>(() => store.Put("doc", null!), "null input rejected");
        Throws<ArgumentNullException>(() => store.ReplaceRange("doc", 0, 0, null!), "null replacement rejected");
        Throws<ArgumentOutOfRangeException>(() => store.ReplaceRange("doc", -1, 0, new MemoryStream()), "negative offset rejected");
        Throws<ArgumentOutOfRangeException>(() => store.ReplaceRange("doc", 0, -1, new MemoryStream()), "negative removal rejected");
        Throws<ArgumentOutOfRangeException>(() => store.ReplaceRange("doc", 0, store.Get("doc").Length + 1, new MemoryStream()), "oversized removal rejected");
        Throws<ArgumentException>(() => store.Put("", new MemoryStream()), "empty file identifier rejected");
        Throws<FileNotFoundException>(() => store.Manifest(new string('A', 64)), "unknown manifest rejected");
        Check(store.Find("missing") == null, "missing root is null");
        Throws<InvalidDataException>(() => store.CopyTo(f1 with { Sha256 = Flip(f1.Sha256) }, new MemoryStream()), "forged file digest rejected");
        Throws<InvalidDataException>(() => store.CopyTo(f1 with { Length = f1.Length + 1 }, new MemoryStream()), "forged file length rejected");
        Throws<FileNotFoundException>(() => store.CopyTo(f1 with { ManifestId = new string('C', 64) }, new MemoryStream()), "unknown manifest root rejected");

        // A deterministic trim: an extent larger than the chunk maximum holds several chunks, so deleting the first
        // chunk's worth of bytes leaves a trimmed suffix slice of the original recipe and reclaims the rest.
        string trimRoot = Path.Combine(root, "trim");
        var trim = new ExtentStore(trimRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        byte[] t1 = Bytes(2 << 20, 0x2468);
        var t0 = trim.Put("t", new MemoryStream(t1));
        var tm0 = trim.Manifest(t0.ManifestId);
        int chunks = tm0.Spans[0].ChunkCount;
        Check(t0.Extents == 1 && chunks >= 2 && tm0.Spans[0].Length == t1.Length, "one multi-chunk extent");
        var t2 = trim.ReplaceRange("t", 0, ChunkMinimum, new MemoryStream());
        var tm1 = trim.Manifest(t2.ManifestId);
        byte[] tExpected = t1[ChunkMinimum..];
        Check(t2.Sha256 == Digest(tExpected) && Read(trim, "t").AsSpan().SequenceEqual(tExpected), "prefix delete reads back");
        Check(tm1.Spans.Count == 2 && tm1.Spans[1].Recipe == tm0.Spans[0].Recipe && tm1.Spans[1].FirstChunk == 1 &&
            tm1.Spans[1].ChunkCount == chunks - 1 && tm1.Spans[0].Recipe != tm0.Spans[0].Recipe &&
            tm1.Spans[0].Length + tm1.Spans[1].Length == tExpected.Length, "prefix delete trims the boundary extent into a slice");
        int trimChunksBefore = Files(trimRoot, "chunks");
        var trimSweep = trim.Collect(["t"]);
        Check(trimSweep.RemovedManifests == 1 && trimSweep.RemovedRecipes == 0 && trimSweep.RemovedFiles == 0,
            "collect drops the old manifest but keeps the partially reused recipe");
        Check(trimSweep.KeptChunks == trimChunksBefore - 1 && Files(trimRoot, "chunks") == trimSweep.KeptChunks &&
            trimSweep.KeptChunks >= chunks - 1, "collect reclaims only the trimmed chunk of a live recipe");
        Check(Read(trim, "t").AsSpan().SequenceEqual(tExpected) && trim.Verify("t").Sha256 == t2.Sha256, "live file survives the sweep");

        // A sequence of edits compared against an in-memory model.
        uint state = 0x9E3779B9;
        uint Next() { state ^= state << 13; state ^= state >> 17; state ^= state << 5; return state; }
        long Pick(long span) => span <= 0 ? 0 : (long)(Next() % (uint)span);
        var model = new List<byte>(Bytes(300 << 10, 0x7711));
        var current = store.Put("model", new MemoryStream(model.ToArray()));
        for (int step = 0; step < 12; step++)
        {
            long offset, remove;
            int add;
            switch (Next() % 5)
            {
                case 0: offset = 0; remove = 0; add = (int)(Next() % 200_000); break;
                case 1: offset = model.Count; remove = 0; add = (int)(Next() % 200_000); break;
                case 2: offset = Pick(model.Count); remove = 0; add = 1 + (int)(Next() % 90_000); break;
                case 3: offset = Pick(model.Count); remove = Math.Min(model.Count - offset, (long)(1 + Next() % 300_000)); add = 0; break;
                default: offset = Pick(model.Count); remove = Math.Min(model.Count - offset, (long)(1 + Next() % 150_000)); add = (int)(Next() % 150_000); break;
            }
            if (model.Count - remove + add > (3 << 20)) add = 0;
            byte[] content = Bytes(add, Next());
            byte[] expected = [.. model.Take((int)offset), .. content, .. model.Skip((int)(offset + remove))];
            model = [.. expected];
            current = store.ReplaceRange("model", offset, remove, new MemoryStream(content));
            if (current.Length != model.Count || current.Sha256 != Digest(expected) || !Read(store, "model").AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException($"Extent store: model step {step}");
            if (step % 4 != 3) continue;
            long from = Pick(model.Count);
            int count = (int)Math.Min(model.Count - from, 1 + Pick(200_000));
            if (!Range(store, "model", from, count).AsSpan().SequenceEqual(expected.AsSpan((int)from, count)) ||
                store.Verify("model").Sha256 != current.Sha256)
                throw new InvalidOperationException($"Extent store: model range {step}");
        }
        Check(true, "twelve replacements match the in-memory model");

        // Incremental collection driven by live file identifiers.
        string gcRoot = Path.Combine(root, "gc");
        var gc = new ExtentStore(gcRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        byte[] a = Bytes(700 << 10, 0x11);
        byte[] b = Bytes(800 << 10, 0x22);
        byte[] c = Bytes(900 << 10, 0x33);
        var ga = gc.Put("a", new MemoryStream(a));
        var gb = gc.Put("b", new MemoryStream(b));
        var gcFile = gc.Put("c", new MemoryStream(c));
        Check(ga.Extents == 1 && gb.Extents == 1 && gcFile.Extents == 1, "one extent per small file");
        int before = Files(gcRoot, "chunks");
        bool threw = false;
        try { gc.Collect(["a"], [new string('B', 64)]); }
        catch (FileNotFoundException) { threw = true; }
        Check(threw && gc.Find("b") != null && gc.Find("c") != null, "unknown retained manifest rejects the sweep before deletion");
        var swept = gc.Collect(["a"]);
        Check(swept.RemovedFiles == 2 && swept.KeptFiles == 1 && swept.KeptManifests == 1 && swept.KeptChunks > 0, "collect drops dead roots");
        Check(gc.Find("b") == null && gc.Find("c") == null && Same(gc.Get("a"), ga) && Read(gc, "a").AsSpan().SequenceEqual(a), "collect keeps live files");
        Check(Files(gcRoot, "chunks") == swept.KeptChunks && swept.KeptChunks < before, "collect keeps only live chunks");
        Throws<FileNotFoundException>(() => gc.Manifest(gb.ManifestId), "collect drops unreachable manifests");
        Throws<FileNotFoundException>(() => gc.CopyTo(gb, new MemoryStream()), "collected version is gone");
        var idle = gc.Collect(["a"]);
        Check(idle.RemovedFiles == 0 && idle.RemovedManifests == 0 && idle.RemovedRecipes == 0 && idle.RemovedChunks == 0, "repeat collect removes nothing");
        gc.Collect(["a", "unknown"]);
        Check(Same(gc.Get("a"), ga), "unknown live identifier keeps nothing and is ignored");

        // Extra retained manifests keep an earlier version; without them its manifest and trimmed chunks go.
        byte[] patch2 = Bytes(1000, 0x5A5A);
        byte[] a2 = [.. a[..100_000], .. patch2, .. a[(100_000 + 1000)..]];
        var ga2 = gc.ReplaceRange("a", 100_000, 1000, new MemoryStream(patch2));
        Check(ga2.Sha256 == Digest(a2) && Read(gc, "a").AsSpan().SequenceEqual(a2), "replacement keeps retained extents");
        var retained = gc.Collect(["a"], [ga.ManifestId]);
        Check(retained.RemovedManifests == 0 && retained.KeptManifests == 2 && Read(gc, ga).AsSpan().SequenceEqual(a) &&
            Range(gc, ga, 100, 400).AsSpan().SequenceEqual(a.AsSpan(100, 400)), "retained manifest keeps the earlier version readable");
        var dropped = gc.Collect(["a"]);
        Check(dropped.RemovedManifests == 1 && dropped.KeptChunks < retained.KeptChunks, "dropping the old manifest reclaims its trimmed chunks");
        Throws<FileNotFoundException>(() => gc.CopyTo(ga, new MemoryStream()), "dropped manifest is gone");
        Check(Files(gcRoot, "chunks") == dropped.KeptChunks && Read(gc, "a").AsSpan().SequenceEqual(a2) && gc.Verify("a").Sha256 == ga2.Sha256,
            "live version stays exact after the sweep");

        // Staging files of interrupted publications are removed and are not counted as live or removed objects.
        string strayFile = Path.Combine(gcRoot, "files", "." + Guid.NewGuid().ToString("N") + ".tmp");
        string strayManifest = Path.Combine(gcRoot, "extents", "FF", "." + Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(strayManifest)!);
        File.WriteAllBytes(strayFile, [1, 2, 3]);
        File.WriteAllBytes(strayManifest, [4, 5, 6]);
        var cleanup = gc.Collect(["a"]);
        Check(!File.Exists(strayFile) && !File.Exists(strayManifest) && cleanup.RemovedFiles == 0 && cleanup.RemovedManifests == 0,
            "collect removes staging files without counting them");

        // Tampering: a damaged chunk, recipe record or manifest is rejected before any data is served.
        string chunkRoot = Path.Combine(root, "tamper-chunk");
        var chunkStore = new ExtentStore(chunkRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        byte[] payload = Bytes(400 << 10, 0x4242);
        var tf = chunkStore.Put("x", new MemoryStream(payload));
        int flipped = 0;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(chunkRoot, "chunks"), "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length == 0) continue;
            int first = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(first ^ 0xFF));
            flipped++;
        }
        var chunkCheck = new ExtentStore(chunkRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        Check(flipped > 0, "tamper setup found chunk objects");
        Throws<InvalidDataException>(() => chunkCheck.CopyTo("x", new MemoryStream()), "tampered chunk rejected on copy");
        Throws<InvalidDataException>(() => chunkCheck.Verify("x"), "tampered chunk rejected on verify");
        Throws<InvalidDataException>(() => chunkCheck.ReadRange("x", 0, 1, new MemoryStream()), "tampered chunk rejected on range");

        string recipeRoot = Path.Combine(root, "tamper-recipe");
        var recipeStore = new ExtentStore(recipeRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        var rf = recipeStore.Put("y", new MemoryStream(payload));
        string recipeFile = Directory.EnumerateFiles(Path.Combine(recipeRoot, "recipes"), "*", SearchOption.AllDirectories).Single();
        using (var stream = new FileStream(recipeFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Position = Math.Max(0, stream.Length / 2);
            int value = stream.ReadByte();
            stream.Position -= 1;
            stream.WriteByte((byte)(value ^ 0x5A));
        }
        var recipeCheck = new ExtentStore(recipeRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        Throws<InvalidDataException>(() => recipeCheck.CopyTo("y", new MemoryStream()), "tampered recipe rejected on copy");
        Throws<InvalidDataException>(() => recipeCheck.ReadRange("y", 0, 1, new MemoryStream()), "tampered recipe rejected on range");
        bool recipeSweepFailed = false;
        try { recipeCheck.Collect(["y"]); }
        catch (InvalidDataException) { recipeSweepFailed = true; }
        Check(recipeSweepFailed && recipeCheck.Find("y") != null && recipeCheck.Manifest(rf.ManifestId).Sha256 == rf.Sha256,
            "damaged recipe rejected by collect without deletion");

        string manifestRoot = Path.Combine(root, "tamper-manifest");
        var manifestStore = new ExtentStore(manifestRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        var mf = manifestStore.Put("x", new MemoryStream(payload));
        var keep = manifestStore.Put("y", new MemoryStream(Bytes(1000, 0x99)));
        string manifestFile = Path.Combine(manifestRoot, "extents", mf.ManifestId[..2], mf.ManifestId);
        using (var stream = new FileStream(manifestFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Position = stream.Length / 2;
            int value = stream.ReadByte();
            stream.Position -= 1;
            stream.WriteByte((byte)(value ^ 0x0F));
        }
        var manifestCheck = new ExtentStore(manifestRoot, new ExtentOptions { ExtentBytes = 2 << 20 });
        Throws<InvalidDataException>(() => manifestCheck.Manifest(mf.ManifestId), "tampered manifest rejected on load");
        Throws<InvalidDataException>(() => manifestCheck.Get("x"), "tampered manifest rejected on root lookup");
        bool manifestSweepFailed = false;
        try { manifestCheck.Collect(["x", "y"]); }
        catch (InvalidDataException) { manifestSweepFailed = true; }
        Check(manifestSweepFailed && manifestCheck.Find("y") != null && Read(manifestCheck, "y").AsSpan().SequenceEqual(Bytes(1000, 0x99)),
            "damaged live manifest rejects the sweep before deletion");

        // Parallel writers, readers and sweeps through two instances over one store stay serialized and exact.
        string parallelRoot = Path.Combine(root, "parallel");
        var left = new ExtentStore(parallelRoot, new ExtentOptions { ExtentBytes = 1 << 20 });
        var right = new ExtentStore(parallelRoot, new ExtentOptions { ExtentBytes = 1 << 20 });
        byte[][] payloads = [.. Enumerable.Range(0, 4).Select(i => Bytes(150 << 10, (uint)(100 + i)))];
        var failures = new ConcurrentBag<Exception>();
        // Two concurrent workers still exercise cross-instance serialization of writes, reads and sweeps
        // without piling lock-waiting threads onto the pool that nested chunk parallelism also needs.
        Parallel.For(0, payloads.Length, new ParallelOptions { MaxDegreeOfParallelism = 2 }, i =>
        {
            try
            {
                var subject = (i & 1) == 0 ? left : right;
                var writer = (i & 1) == 0 ? right : left;
                for (int round = 0; round < 2; round++)
                {
                    writer.Put("shared", new MemoryStream(payloads[(i + round) % payloads.Length]));
                    subject.Collect(["shared"]);
                    writer.Put("extra-" + i, new MemoryStream(payloads[i]));
                    subject.Verify("shared");
                    subject.CopyTo("shared", new MemoryStream());
                }
            }
            catch (Exception error) { failures.Add(error); }
        });
        if (!failures.IsEmpty) throw new InvalidOperationException("Extent store: parallel writers, readers and sweeps stay consistent: " + failures.First());
        Console.WriteLine("PASS extent store: parallel writers, readers and sweeps stay consistent");
        byte[] finalBytes = Read(left, "shared");
        Check(left.Verify("shared").Sha256 == Digest(finalBytes) &&
            payloads.Any(p => p.AsSpan().SequenceEqual(finalBytes)), "parallel final state is one whole version");

        // The main store finally collects down to the one live document.
        var mainSweep = store.Collect(["doc"]);
        Check(mainSweep.RemovedFiles > 0 && Same(store.Get("doc"), f2) && Read(store, "doc").AsSpan().SequenceEqual(v2) &&
            store.Verify("doc").Sha256 == f2.Sha256, "main store collects to the live document");
        Throws<FileNotFoundException>(() => store.Get("head"), "collected file root is gone");
        Throws<FileNotFoundException>(() => store.Manifest(f1.ManifestId), "collected manifest is gone");
    }

    // Chunk minimum of the chunk store format: the first chunk of a multi-chunk extent is never shorter.
    private const int ChunkMinimum = 64 << 10;
}
