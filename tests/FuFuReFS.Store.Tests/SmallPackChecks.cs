using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS.Store;

internal static class SmallPackChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Small pack: " + label);
        Console.WriteLine("PASS small pack: " + label);
    }

    private static void Rejects<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception e) { throw new InvalidOperationException($"Small pack: {label} threw {e.GetType().Name} instead of {typeof(T).Name}", e); }
        throw new InvalidOperationException("Small pack: " + label + " was accepted");
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static string[] AllFiles(string directory) =>
        Directory.GetFiles(directory, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false });

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        byte[] text = Encoding.UTF8.GetBytes("shared small payload");
        byte[] other = Encoding.UTF8.GetBytes("another payload");
        byte[] empty = [];
        string unicode = Path.Combine("目錄", "名稱.txt");

        // Limits are rejected before anything is created on disk.
        string rejected = Path.Combine(root, "rejected");
        var bad = new[]
        {
            new SmallPackOptions { MaxEntryBytes = 0 },
            new SmallPackOptions { MaxPackBytes = 100, MaxEntryBytes = 200 },
            new SmallPackOptions { MaxPackBytes = (1 << 30) + 1 },
            new SmallPackOptions { MaxEntries = 0 },
            new SmallPackOptions { MaxIndexBytes = 8 },
            new SmallPackOptions { MaxPathBytes = 0 },
            new SmallPackOptions { Compression = (SmallPackCompression)9 },
        };
        foreach (var options in bad)
        {
            var candidate = options;
            Rejects<ArgumentOutOfRangeException>(() => new SmallPackStore(Path.Combine(rejected, "store"), candidate), "invalid limits");
        }
        Check(!Directory.Exists(rejected), "invalid limits fail before opening the store");

        string db = Path.Combine(root, "store");
        var store = new SmallPackStore(db);
        string packs = Path.Combine(db, "packs");

        // Identical content shares one slice; empty content is a zero-length slice; UTF-8 paths round-trip.
        var receipt = store.Build(new[]
        {
            SmallPackInput.FromBytes(Path.Combine("a", "one.txt"), text),
            SmallPackInput.FromBytes(Path.Combine("a", "copy.txt"), text),
            SmallPackInput.FromBytes("empty", empty),
            SmallPackInput.FromBytes("empty2", empty),
            SmallPackInput.FromBytes(unicode, other),
        }).Single();
        Check(receipt.Entries.Count == 5 && receipt.Slices == 3, "identical content shares one slice per pack");
        Check(receipt.LogicalBytes == text.Length * 2 + other.Length && receipt.DeduplicatedBytes == text.Length &&
            receipt.StoredBytes == text.Length + other.Length, "receipt accounts logical, deduplicated and stored bytes");
        string packPath = Path.Combine(packs, receipt.PackId + ".pack");
        string indexPath = Path.Combine(packs, receipt.PackId + ".index");
        Check(new FileInfo(packPath).Length == receipt.StoredBytes && new FileInfo(indexPath).Length == receipt.IndexBytes,
            "pack and index sizes match the receipt");
        Check(receipt.Entries[0].Offset == 0 && receipt.Entries[1].Offset == 0 &&
            receipt.Entries[1].Sha256 == receipt.Entries[0].Sha256 && receipt.Entries[0].Sha256 == Digest(text),
            "duplicate entry reuses the first slice and the SHA-256 of the content");
        Check(receipt.Entries[2].StoredLength == 0 && receipt.Entries[2].Sha256 == Digest(empty),
            "empty content stores a zero-length slice");
        Check((File.GetAttributes(packPath) & FileAttributes.ReadOnly) != 0 && (File.GetAttributes(indexPath) & FileAttributes.ReadOnly) != 0,
            "published pack and index are read-only");
        if (!(OperatingSystem.IsLinux() && Environment.UserName == "root"))
            Rejects<UnauthorizedAccessException>(() => { using var write = File.OpenWrite(packPath); }, "published pack refuses a writer");

        var reader = store.Open(receipt.PackId);
        Check(reader.Entries.Count == 5 && reader.DataLength == receipt.StoredBytes && reader.PackId == receipt.PackId,
            "open loads the validated index and data length");
        Check(reader.Read(Path.Combine("a", "one.txt")).SequenceEqual(text), "read by path verifies and returns the whole entry");
        Check(reader.Read("a/one.txt").SequenceEqual(text), "alternate separators normalize to the stored key");
        Check(reader.Read(Path.Combine("a", "copy.txt")).SequenceEqual(text), "duplicate path returns the same verified bytes");
        Check(reader.ReadDigest(Digest(other)).SequenceEqual(other) && reader.ReadDigest(Digest(other).ToLowerInvariant()).SequenceEqual(other),
            "SHA-256 addressed read ignores hex case");
        Check(reader.Read("empty").Length == 0, "empty entry round trip");
        Check(reader.TryGet(unicode, out var located) && located.Sha256 == Digest(other), "unicode path lookup");
        Check(reader.TryGetDigest(Digest(text), out var byDigest) && byDigest.Offset == 0, "digest lookup finds the shared slice");
        Check(!reader.TryGet("missing", out _) && !reader.TryGetDigest(Digest(Encoding.UTF8.GetBytes("absent")), out _), "unknown path and digest report false");
        Rejects<FileNotFoundException>(() => reader.Read("missing"), "missing entry");
        Rejects<FileNotFoundException>(() => reader.ReadDigest(Digest(Encoding.UTF8.GetBytes("absent"))), "missing digest");
        Check(store.Read(receipt.PackId, Path.Combine("a", "one.txt")).SequenceEqual(text), "one-shot store read");
        var fresh = new SmallPackStore(db);
        Check(fresh.Read(receipt.PackId, Path.Combine("a", "one.txt")).SequenceEqual(text) && fresh.List().SequenceEqual(new[] { receipt.PackId }),
            "a new instance reads the published pack");

        // Build from files, with and without the expected digest.
        string sources = Path.Combine(root, "sources");
        Directory.CreateDirectory(sources);
        string sourceFile = Path.Combine(sources, "payload.bin");
        File.WriteAllBytes(sourceFile, other);
        var fromFile = store.Build(new[] { SmallPackInput.FromFile(Path.Combine("files", "payload.bin"), sourceFile, Digest(other)) }).Single();
        Check(store.Read(fromFile.PackId, Path.Combine("files", "payload.bin")).SequenceEqual(other), "build from a file checks the expected digest");
        Rejects<InvalidDataException>(() => store.Build(new[] { SmallPackInput.FromFile("changed", sourceFile, Digest(text)) }), "mismatched expected digest");
        Rejects<FileNotFoundException>(() => store.Build(new[] { SmallPackInput.FromFile("missing", Path.Combine(sources, "nope.bin")) }), "missing source file");
        Rejects<ArgumentException>(() => store.Build(new[] { SmallPackInput.FromBytes("too-big", new byte[(64 << 10) + 1]) }), "entry above MaxEntryBytes");
        string bigFile = Path.Combine(sources, "big.bin");
        File.WriteAllBytes(bigFile, new byte[64 * 1024 + 1]);
        Rejects<ArgumentException>(() => store.Build(new[] { SmallPackInput.FromFile("big", bigFile) }), "source above MaxEntryBytes");
        Check(store.List().Count == 2, "failed builds publish nothing and leave no extra packs");

        // Optional compression keeps only slices that actually shrink.
        string compressed = Path.Combine(root, "compressed");
        var brotli = new SmallPackStore(compressed, new SmallPackOptions { Compression = SmallPackCompression.Brotli });
        byte[] repeated = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("compressible small file text;", 64)));
        byte[] random = new byte[2048];
        new Random(7).NextBytes(random);
        var packed = brotli.Build(new[]
        {
            SmallPackInput.FromBytes("text", repeated),
            SmallPackInput.FromBytes("text-copy", repeated),
            SmallPackInput.FromBytes("random", random),
            SmallPackInput.FromBytes("empty", empty),
            SmallPackInput.FromBytes("tiny", new byte[] { 0x41 }),
        }).Single();
        var textEntry = packed.Entries.Single(e => e.Path == "text");
        var randomEntry = packed.Entries.Single(e => e.Path == "random");
        Check(textEntry.Compression == SmallPackCompression.Brotli && textEntry.StoredLength < textEntry.Length && textEntry.Length == repeated.Length,
            "compressible entry is stored smaller");
        Check(packed.Entries.Single(e => e.Path == "text-copy").Offset == textEntry.Offset && packed.Slices == 4 &&
            packed.DeduplicatedBytes == repeated.Length, "compressed duplicate shares the compressed slice");
        Check(randomEntry.Compression == SmallPackCompression.None && randomEntry.StoredLength == randomEntry.Length,
            "incompressible entry stays uncompressed");
        Check(packed.Entries.Single(e => e.Path == "empty").Compression == SmallPackCompression.None &&
            packed.Entries.Single(e => e.Path == "tiny").Compression == SmallPackCompression.None,
            "empty and one-byte entries are never compressed");
        Check(packed.StoredBytes == packed.Entries.Where(e => e.Path is "text" or "random" or "tiny").Sum(e => (long)e.StoredLength) &&
            packed.StoredBytes < packed.LogicalBytes, "compressed pack records stored bytes");
        var compressedReader = brotli.Open(packed.PackId);
        Check(compressedReader.Read("text").SequenceEqual(repeated) && compressedReader.Read("text-copy").SequenceEqual(repeated) &&
            compressedReader.Read("random").SequenceEqual(random) && compressedReader.ReadDigest(Digest(repeated)).SequenceEqual(repeated) &&
            compressedReader.Read("empty").Length == 0 && compressedReader.Read("tiny").SequenceEqual(new byte[] { 0x41 }),
            "compressed slices read back exactly");

        // Rollover: entry count, pack bytes and index bytes each start a new immutable pack.
        string many = Path.Combine(root, "many");
        var small = new SmallPackStore(many, new SmallPackOptions { MaxEntries = 2 });
        var inputs = Enumerable.Range(0, 5).Select(i => SmallPackInput.FromBytes($"f{i}", Encoding.UTF8.GetBytes("value-" + i))).ToArray();
        var batches = small.Build(inputs);
        Check(batches.Count == 3 && batches.Sum(r => r.Entries.Count) == 5 && batches.All(r => r.Entries.Count <= 2) && batches[0].Entries.Count == 2,
            "rollover respects MaxEntries");
        Check(inputs.All(i => small.Read(batches.Single(b => b.Entries.Any(e => e.Path == i.Path)).PackId, i.Path).SequenceEqual(i.Bytes!.Value.ToArray())) &&
            small.List().Count == 3, "entries resolve across rolled packs");
        string tight = Path.Combine(root, "tight");
        var tightStore = new SmallPackStore(tight, new SmallPackOptions { MaxEntryBytes = 16, MaxPackBytes = 32 });
        var tightBatches = tightStore.Build(Enumerable.Range(0, 4)
            .Select(i => SmallPackInput.FromBytes($"b{i}", Enumerable.Repeat((byte)('A' + i), 10).ToArray())).ToArray());
        Check(tightBatches.Count == 2 && tightBatches[0].StoredBytes == 30 && tightBatches[1].StoredBytes == 10 &&
            tightBatches[0].Slices == 3 && tightBatches[0].DeduplicatedBytes == 0, "rollover respects MaxPackBytes");
        string narrow = Path.Combine(root, "narrow");
        var narrowStore = new SmallPackStore(narrow, new SmallPackOptions { MaxPathBytes = 8, MaxIndexBytes = 68 + 64 + 8 });
        var narrowBatches = narrowStore.Build(Enumerable.Range(0, 3).Select(i => SmallPackInput.FromBytes($"e{i}", Encoding.UTF8.GetBytes("x" + i))).ToArray());
        Check(narrowBatches.Count == 3 && narrowBatches.All(r => r.IndexBytes <= 68 + 64 + 8), "rollover respects MaxIndexBytes");
        Rejects<ArgumentException>(() => narrowStore.Build(new[] { SmallPackInput.FromBytes("toolongpath", text) }), "path above MaxPathBytes");

        // Untrusted inputs: escaping paths, duplicated keys, malformed digests and pack IDs are refused.
        foreach (var input in new[]
        {
            SmallPackInput.FromBytes("../escape", text),
            SmallPackInput.FromBytes("a/../escape", text),
            SmallPackInput.FromBytes(Path.Combine(root, "absolute"), text),
            new SmallPackInput { Path = "no-source" },
            new SmallPackInput { Path = "both", Source = sourceFile, Bytes = text },
            new SmallPackInput { Path = "bad-digest", Source = sourceFile, Sha256 = "not-a-digest" },
        })
            Rejects<ArgumentException>(() => store.Build(new[] { input }), "untrusted input");
        Check(true, "escaping paths, missing sources and malformed digests are rejected");
        Rejects<ArgumentException>(() => store.Build(new[] { SmallPackInput.FromBytes("dup", text), SmallPackInput.FromBytes("dup", other) }), "duplicate path in one batch");
        Rejects<ArgumentException>(() => store.Open("../" + new string('0', 32)), "escaping pack ID");
        Rejects<ArgumentException>(() => store.Open(new string('A', 32)), "non-canonical pack ID");
        Rejects<ArgumentException>(() => store.Read(receipt.PackId, "../escape"), "escaping entry path");
        Rejects<ArgumentException>(() => reader.Read(Path.Combine(root, "absolute")), "rooted entry path");
        Rejects<ArgumentException>(() => reader.TryGetDigest("xyz", out _), "malformed digest");
        Rejects<FileNotFoundException>(() => store.Open(new string('0', 32)), "unknown pack ID");
        Check(store.List().Count == 2, "rejected operations leave the store unchanged");

        // Untrusted bytes: a checksum mismatch, a changed slice, a truncated or missing file are all refused.
        string corrupt = Path.Combine(root, "corrupt");
        var cstore = new SmallPackStore(corrupt);
        var baseReceipt = cstore.Build(new[] { SmallPackInput.FromBytes("a", text), SmallPackInput.FromBytes("b", other) }).Single();
        string cpack = Path.Combine(corrupt, "packs", baseReceipt.PackId + ".pack");
        string cindex = Path.Combine(corrupt, "packs", baseReceipt.PackId + ".index");
        byte[] indexBytes = File.ReadAllBytes(cindex);
        File.SetAttributes(cindex, FileAttributes.Normal);
        byte[] flipped = indexBytes.ToArray();
        flipped[^1] ^= 1;
        File.WriteAllBytes(cindex, flipped);
        Rejects<InvalidDataException>(() => cstore.Open(baseReceipt.PackId), "corrupted index checksum");
        File.WriteAllBytes(cindex, indexBytes.AsSpan(0, indexBytes.Length - 1).ToArray());
        Rejects<InvalidDataException>(() => cstore.Open(baseReceipt.PackId), "truncated index");
        File.WriteAllBytes(cindex, indexBytes);
        Check(cstore.Open(baseReceipt.PackId).Entries.Count == 2, "restored index validates again");
        File.SetAttributes(cpack, FileAttributes.Normal);
        byte[] packBytes = File.ReadAllBytes(cpack);
        packBytes[baseReceipt.Entries.Single(e => e.Path == "a").Offset] ^= 1;
        File.WriteAllBytes(cpack, packBytes);
        var damaged = cstore.Open(baseReceipt.PackId);
        Rejects<InvalidDataException>(() => damaged.Read("a"), "changed slice bytes");
        Check(damaged.Read("b").SequenceEqual(other), "an undamaged slice still reads beside a damaged one");
        File.WriteAllBytes(cpack, packBytes.AsSpan(0, packBytes.Length - 1).ToArray());
        Rejects<InvalidDataException>(() => cstore.Open(baseReceipt.PackId), "truncated pack data");
        File.Delete(cpack);
        Rejects<FileNotFoundException>(() => cstore.Open(baseReceipt.PackId), "missing pack data");
        File.Delete(cindex);
        Rejects<FileNotFoundException>(() => cstore.Open(baseReceipt.PackId), "missing index");
        string swap = Path.Combine(root, "swap");
        var sstore = new SmallPackStore(swap);
        var shortPack = sstore.Build(new[] { SmallPackInput.FromBytes("x", Encoding.UTF8.GetBytes("short")) }).Single();
        var longPack = sstore.Build(new[] { SmallPackInput.FromBytes("y", new byte[100]) }).Single();
        string shortIndex = Path.Combine(swap, "packs", shortPack.PackId + ".index");
        string longIndex = Path.Combine(swap, "packs", longPack.PackId + ".index");
        File.SetAttributes(shortIndex, FileAttributes.Normal);
        File.SetAttributes(longIndex, FileAttributes.Normal);
        File.Delete(shortIndex);
        File.Copy(longIndex, shortIndex);
        Rejects<InvalidDataException>(() => sstore.Open(shortPack.PackId), "index pointing at another pack");

        // Collection removes only packs outside the live set, plus stale temporary files and nothing unknown.
        string gcRoot = Path.Combine(root, "gc");
        var gcStore = new SmallPackStore(gcRoot);
        var live = Enumerable.Range(0, 3)
            .Select(i => gcStore.Build(new[] { SmallPackInput.FromBytes($"f{i}", Encoding.UTF8.GetBytes("gc-" + i)) }).Single()).ToArray();
        string foreign = Path.Combine(gcRoot, "packs", "notes.txt");
        File.WriteAllText(foreign, "not a pack");
        string stale = Path.Combine(gcRoot, "packs", "." + new string('a', 32) + ".pack.tmp");
        File.WriteAllText(stale, "crashed build");
        Check(gcStore.List().Count == 3, "list reports published packs");
        Rejects<ArgumentException>(() => gcStore.Collect(new[] { live[0].PackId, "../escape" }), "invalid live pack ID");
        Check(gcStore.List().Count == 3 && File.Exists(foreign) && File.Exists(stale), "invalid live IDs abort before any deletion");
        var removed = gcStore.Collect(new[] { live[0].PackId, live[1].PackId });
        Check(removed.RemovedPacks == 1 && removed.RemovedIndexes == 1 && removed.RemovedTemporary == 1 &&
            removed.RemovedBytes == live[2].StoredBytes + live[2].IndexBytes + "crashed build".Length,
            "collection removes unreferenced packs, their indexes and stale staged files");
        Check(File.Exists(foreign) && gcStore.List().SequenceEqual(new[] { live[0].PackId, live[1].PackId }.OrderBy(x => x, StringComparer.Ordinal)),
            "unknown files and live packs survive collection");
        Check(gcStore.Read(live[0].PackId, "f0").SequenceEqual(Encoding.UTF8.GetBytes("gc-0")), "live pack remains readable after collection");
        Rejects<FileNotFoundException>(() => gcStore.Open(live[2].PackId), "collected pack is gone");
        var snapshot = gcStore.Open(live[1].PackId);
        var everything = gcStore.Collect(Array.Empty<string>());
        Check(everything.RemovedPacks == 2 && everything.RemovedIndexes == 2 && everything.RemovedTemporary == 0 && gcStore.List().Count == 0 &&
            File.Exists(foreign), "an empty live set collects every pack");
        Rejects<FileNotFoundException>(() => snapshot.Read("f1"), "a reader snapshot cannot read a collected pack");

        // Read limits bound memory: smaller limits refuse an index whose entries do not fit.
        string limits = Path.Combine(root, "limits");
        var generous = new SmallPackStore(limits, new SmallPackOptions { MaxEntryBytes = 64 << 10 });
        var limited = generous.Build(new[] { SmallPackInput.FromBytes("payload", new byte[200]) }).Single();
        var parsimonious = new SmallPackStore(limits, new SmallPackOptions { MaxEntryBytes = 100 });
        Rejects<InvalidDataException>(() => parsimonious.Open(limited.PackId), "entry above the read-time MaxEntryBytes");
        Check(generous.Read(limited.PackId, "payload").Length == 200, "the original limits still read the pack");

        // An empty batch publishes nothing; cancellation is honoured by every entry point.
        Check(store.Build(Array.Empty<SmallPackInput>()).Count == 0, "an empty batch publishes nothing");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Rejects<OperationCanceledException>(() => store.Build(new[] { SmallPackInput.FromBytes("x", text) }, canceled.Token), "canceled build");
        Rejects<OperationCanceledException>(() => store.Collect(new[] { receipt.PackId }, canceled.Token), "canceled collection");
        Rejects<OperationCanceledException>(() => store.Open(receipt.PackId, canceled.Token), "canceled open");
        Rejects<OperationCanceledException>(() => reader.Read(Path.Combine("a", "one.txt"), canceled.Token), "canceled read");
        Check(true, "cancellation is observed before any work");

        // Readers and builders share the lock; collection needs it exclusively and still overlaps safely.
        string shared = Path.Combine(root, "shared");
        var sharedStore = new SmallPackStore(shared);
        var sharedPack = sharedStore.Build(Enumerable.Range(0, 8)
            .Select(i => SmallPackInput.FromBytes($"k{i}", Encoding.UTF8.GetBytes(new string((char)('a' + i), 512)))).ToArray()).Single();
        var errors = new ConcurrentQueue<Exception>();
        using var start = new ManualResetEventSlim(false);
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                start.Wait();
                for (int round = 0; round < 20; round++)
                {
                    var sharedReader = sharedStore.Open(sharedPack.PackId);
                    for (int i = 0; i < 8; i++)
                    {
                        byte[] content = sharedReader.Read($"k{i}");
                        if (content.Length != 512 || content[0] != (byte)('a' + i)) throw new InvalidDataException("concurrent read");
                    }
                }
            }
            catch (Exception e) { errors.Enqueue(e); }
        })).ToArray();
        var writer = Task.Run(() =>
        {
            try
            {
                start.Wait();
                for (int round = 0; round < 5; round++)
                {
                    var extra = sharedStore.Build(new[] { SmallPackInput.FromBytes("extra", Encoding.UTF8.GetBytes("extra-" + round)) }).Single();
                    if (!sharedStore.Read(extra.PackId, "extra").SequenceEqual(Encoding.UTF8.GetBytes("extra-" + round)))
                        throw new InvalidDataException("concurrent build");
                    sharedStore.Collect(new[] { sharedPack.PackId });
                }
            }
            catch (Exception e) { errors.Enqueue(e); }
        });
        start.Set();
        Task.WaitAll(readers.Append(writer).ToArray());
        Check(errors.IsEmpty && sharedStore.List().SequenceEqual(new[] { sharedPack.PackId }) &&
            AllFiles(Path.Combine(shared, "packs")).All(f => !Path.GetFileName(f).StartsWith('.')),
            "readers, builders and collection overlap safely without staged leftovers");
    }
}
