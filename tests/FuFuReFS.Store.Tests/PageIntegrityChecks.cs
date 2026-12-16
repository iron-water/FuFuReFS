using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FuFuReFS.Store;

// The page index is a disposable cache with its own checksums. These checks rewrite a real root and its
// leaves with self-consistent digests but broken structure, so every case would serve wrong rows (or
// crash) unless the reader falls back to the authoritative v2 replay.
internal static class PageIntegrityChecks
{
    private const string Rows = "rows";
    private const int RowCount = 300;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }

    internal static void Run(string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, Rows));
        Directory.CreateDirectory(Path.Combine(source, "zzz"));
        File.WriteAllText(Path.Combine(source, "aaa.txt"), "alpha");
        for (int i = 0; i < RowCount; i++) File.WriteAllText(Path.Combine(source, Rows, $"f{i:D4}"), "v" + i);
        File.WriteAllText(Path.Combine(source, "zzz", "tail"), "omega");
        var store = SnapshotStore.Open(Path.Combine(root, "store"), new StoreOptions { UsePageIndex = true });
        var built = store.Initialize("main", source);
        string Read(GenerationId id, string path)
        {
            using var reader = new StreamReader(store.OpenRead(id, path));
            return reader.ReadToEnd();
        }
        string[] Children() => Enumerable.Range(0, RowCount).Select(i => Path.Combine(Rows, $"f{i:D4}")).ToArray();
        string[] Listed(GenerationId id) =>
            store.ReadDirectoryPage(id, Rows, count: 65536).Entries.Select(e => e.RelativePath).ToArray();

        Check(Listed(built).SequenceEqual(Children()) && Read(built, "zzz/tail") == "omega",
            "reads without an index use the v2 manifest");
        var report = store.BuildPageIndex(built);
        Check(!report.Incremental && report.Pages == 2 && report.SharedPages == 0 && report.RewrittenPages == 2 &&
            report.Generation == built, "the fixture index has two full leaves");
        Check(Listed(built).SequenceEqual(Children()) && Read(built, Path.Combine(Rows, "f0008")) == "v8" &&
            Read(built, "zzz/tail") == "omega", "a fresh index serves the verified generation");

        string pageArea = Path.Combine(store.Root, "locks", "pages-v1");
        string RootPath(GenerationId id) => Path.Combine(pageArea, id.Value + ".root");
        string LeafPath(string digest) => Path.Combine(pageArea, digest + ".leaf");
        byte[] rootBytes = File.ReadAllBytes(RootPath(built));
        var pristine = Directory.EnumerateFiles(pageArea).ToDictionary(f => Path.GetFileName(f)!, File.ReadAllBytes);
        void Restore()
        {
            foreach (string file in Directory.EnumerateFiles(pageArea).ToArray()) File.Delete(file);
            foreach (var (name, bytes) in pristine) File.WriteAllBytes(Path.Combine(pageArea, name), bytes);
        }
        byte[] Pack(byte[] body) => [.. SHA256.HashData(body), .. body];
        JsonNode ParseRoot(byte[] file) => JsonNode.Parse(file.AsSpan(32)) ?? throw new InvalidOperationException("Root has no body.");
        JsonObject Fence(JsonNode document, int index) => document["Pages"]![index]!.AsObject();
        string LeafDigest(JsonNode document, int index) => Fence(document, index)["Digest"]!.GetValue<string>();
        JsonArray LeafRows(string digest) => JsonNode.Parse(File.ReadAllBytes(LeafPath(digest)))!.AsArray();
        string WriteLeaf(JsonArray rows)
        {
            byte[] payload = Encoding.UTF8.GetBytes(rows.ToJsonString());
            string digest = Convert.ToHexString(SHA256.HashData(payload));
            File.WriteAllBytes(LeafPath(digest), payload);
            return digest;
        }
        JsonObject Row(JsonArray rows, string path) =>
            rows.Single(r => r!["Entry"]!["RelativePath"]!.GetValue<string>() == path)!.AsObject();
        void WriteRoot(JsonNode document) => File.WriteAllBytes(RootPath(built), Pack(Encoding.UTF8.GetBytes(document.ToJsonString())));
        void ExpectV2(string label)
        {
            Check(Listed(built).SequenceEqual(Children()), label + ": the directory page falls back to v2");
            Check(Read(built, Path.Combine(Rows, "f0008")) == "v8" && Read(built, "zzz/tail") == "omega",
                label + ": point reads fall back to v2");
        }
        void Corrupt(string label, Action<JsonNode> damage)
        {
            var document = ParseRoot(rootBytes);
            damage(document);
            WriteRoot(document);
            ExpectV2(label);
            Restore();
        }

        // Positive controls: a structurally valid root and leaf are served by the index, so the fallback
        // checks below cannot pass vacuously.
        {
            var document = ParseRoot(rootBytes);
            var rows = LeafRows(LeafDigest(document, 1));
            Row(rows, Path.Combine("zzz", "tail"))["Entry"]!["Length"] = 4096;
            Fence(document, 1)["Digest"] = WriteLeaf(rows);
            WriteRoot(document);
            var tail = store.ReadDirectoryPage(built, "zzz").Entries.Single();
            Check(tail.RelativePath == Path.Combine("zzz", "tail") && tail.Length == 4096, "a valid leaf serves the directory page");
            Restore();
        }
        {
            var document = ParseRoot(rootBytes);
            var rows = LeafRows(LeafDigest(document, 1));
            Row(rows, Path.Combine("zzz", "tail"))["OwnerPath"] = Path.Combine(Rows, "f0000");
            Fence(document, 1)["Digest"] = WriteLeaf(rows);
            WriteRoot(document);
            Check(Read(built, "zzz/tail") == "v0", "a valid leaf serves point reads");
            Restore();
        }

        foreach (var (name, value) in new (string, JsonNode)[] { ("Sha256", "broken"), ("Kind", 999),
            ("Length", -1), ("LastWriteUtcTicks", long.MaxValue) })
        {
            Corrupt("invalid entry " + name, document =>
            {
                var rows = LeafRows(LeafDigest(document, 0));
                var row = Row(rows, Path.Combine(Rows, "f0008"));
                row["Entry"]![name] = value;
                row["OwnerPath"] = Path.Combine(Rows, "f0000");
                Fence(document, 0)["Digest"] = WriteLeaf(rows);
            });
        }
        Corrupt("a null leaf row", document =>
        {
            var rows = LeafRows(LeafDigest(document, 0));
            rows[11] = null;
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
        });
        Corrupt("a leaf row without an entry", document =>
        {
            var rows = LeafRows(LeafDigest(document, 0));
            rows[11]!["Entry"] = null;
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
        });
        Corrupt("a null trailing leaf row", document =>
        {
            var rows = LeafRows(LeafDigest(document, 1));
            rows[^1] = null;
            Fence(document, 1)["Digest"] = WriteLeaf(rows);
        });
        Corrupt("shuffled leaf rows", document =>
        {
            var rows = LeafRows(LeafDigest(document, 0));
            var earlier = rows[10]!.DeepClone();
            var later = rows[11]!.DeepClone();
            rows[10] = later;
            rows[11] = earlier;
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
        });
        Corrupt("duplicated leaf rows", document =>
        {
            var rows = LeafRows(LeafDigest(document, 0));
            rows[11] = rows[10]!.DeepClone();
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
        });
        Corrupt("rows overlapping the previous fence", document =>
        {
            var rows = new JsonArray(LeafRows(LeafDigest(document, 0))[^1]!.DeepClone());
            foreach (var row in LeafRows(LeafDigest(document, 1))) rows.Add(row!.DeepClone());
            var fence = Fence(document, 1);
            fence["Digest"] = WriteLeaf(rows);
            fence["Count"] = rows.Count;
        });
        Corrupt("a truncated leaf whose fence was rewritten", document =>
        {
            var rows = LeafRows(LeafDigest(document, 1));
            var cut = new JsonArray(rows.Take(10).Select(r => r!.DeepClone()).ToArray());
            var fence = Fence(document, 1);
            fence["Digest"] = WriteLeaf(cut);
            fence["Last"] = cut[^1]!["Entry"]!["RelativePath"]!.GetValue<string>();
        });
        Corrupt("a truncated leaf", document =>
        {
            var rows = LeafRows(LeafDigest(document, 1));
            var cut = new JsonArray(rows.Take(10).Select(r => r!.DeepClone()).ToArray());
            Fence(document, 1)["Digest"] = WriteLeaf(cut);
        });
        Corrupt("a non-hex fence digest", document => Fence(document, 1)["Digest"] = new string('Z', 64));
        Corrupt("a short fence digest", document => Fence(document, 1)["Digest"] = "ABCDEF");
        Corrupt("a lowered fence digest", document => Fence(document, 1)["Digest"] = LeafDigest(document, 1).ToLowerInvariant());
        Corrupt("a fence digest without a leaf", document =>
            Fence(document, 1)["Digest"] = Convert.ToHexString(SHA256.HashData("absent"u8.ToArray())));
        Corrupt("a fence count above the leaf bound", document => Fence(document, 1)["Count"] = 257);
        Corrupt("a non-canonical fence key", document => Fence(document, 1)["Last"] = Rows + "//f0299");
        Corrupt("reordered fences", document =>
        {
            var fences = document["Pages"]!.AsArray();
            var front = fences[0]!.DeepClone();
            fences[0] = fences[1]!.DeepClone();
            fences[1] = front;
        });
        Corrupt("duplicated fences", document =>
        {
            var fences = document["Pages"]!.AsArray();
            fences[1] = fences[0]!.DeepClone();
            document["Count"] = 512;
        });
        Corrupt("a root with a dropped trailing fence", document => document["Pages"]!.AsArray().RemoveAt(1));
        Corrupt("a root without proof", document => document["Proof"] = null);
        Corrupt("a root proving another generation", document => document["Proof"]![0]!["Id"]!["Value"] = Guid.NewGuid().ToString("N"));
        Corrupt("a root with a foreign manifest digest", document => document["Proof"]![0]!["Digest"] = Convert.ToBase64String(new byte[32]));
        Corrupt("a root with a short proof digest", document => document["Proof"]![0]!["Digest"] = Convert.ToBase64String(new byte[16]));
        Corrupt("a root with an invalid proof identifier", document => document["Proof"]![0]!["Id"]!["Value"] = "not-a-generation");
        Corrupt("a root without pages", document => document["Pages"] = null);
        Corrupt("a root without the current format", document => { document.AsObject().Remove("Format"); document.AsObject().Remove("Count"); });

        // Raw damage: a broken checksum, a cut file, an empty file and a foreign document all fall back.
        File.WriteAllBytes(RootPath(built), [.. rootBytes[..^1], (byte)(rootBytes[^1] ^ 1)]);
        ExpectV2("a root with one flipped byte");
        File.WriteAllBytes(RootPath(built), rootBytes[..16]);
        ExpectV2("a root cut inside its digest prefix");
        File.WriteAllBytes(RootPath(built), rootBytes[..(rootBytes.Length / 2)]);
        ExpectV2("a root cut inside its body");
        File.WriteAllBytes(RootPath(built), []);
        ExpectV2("an empty root file");
        Restore();
        File.WriteAllBytes(RootPath(built), Pack("{}"u8.ToArray()));
        ExpectV2("a root that is not a page document");
        File.WriteAllBytes(RootPath(built), Pack("null"u8.ToArray()));
        ExpectV2("a null root document");
        Restore();
        string leaf = LeafPath(LeafDigest(ParseRoot(rootBytes), 0));
        File.WriteAllBytes(leaf, File.ReadAllBytes(leaf)[..100]);
        ExpectV2("a leaf cut inside its payload");
        File.WriteAllBytes(leaf, []);
        ExpectV2("an empty leaf file");
        File.Delete(leaf);
        ExpectV2("a missing leaf file");
        Restore();

        // Lazy leaf access: a page and a point read answered by the intact first leaf never read the
        // damaged second leaf. The written row values prove the index, not the v2 replay, answered them.
        {
            var document = ParseRoot(rootBytes);
            var rows = LeafRows(LeafDigest(document, 0));
            Row(rows, Path.Combine(Rows, "f0000"))["Entry"]!["Length"] = 777;
            Row(rows, Path.Combine(Rows, "f0008"))["OwnerPath"] = Path.Combine(Rows, "f0000");
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
            WriteRoot(document);
            File.Delete(LeafPath(LeafDigest(document, 1)));
            var limited = store.ReadDirectoryPage(built, Rows, count: 100);
            Check(limited.Entries.Count == 100 && limited.NextAfter == Path.Combine(Rows, "f0099") && limited.Entries[0].Length == 777,
                "a page from an intact leaf never reads a damaged later leaf");
            Check(Read(built, Path.Combine(Rows, "f0008")) == "v0",
                "point reads inside an intact leaf never read a damaged later leaf");
            Restore();
        }

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool stopped = false;
        try { store.BuildPageIndex(built, canceled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "cancellation interrupts a page build");
        stopped = false;
        try { store.ReadDirectoryPage(built, Rows, ct: canceled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "cancellation interrupts a page read");

        // A damaged parent index must rebuild the whole index from the v2 replay instead of failing.
        {
            var document = ParseRoot(rootBytes);
            var rows = LeafRows(LeafDigest(document, 0));
            rows[11] = null;
            Fence(document, 0)["Digest"] = WriteLeaf(rows);
            WriteRoot(document);
            GenerationId next;
            using (var change = store.BeginChanges("main", built))
            {
                change.Write(Path.Combine(Rows, "f0005"), "changed"u8);
                next = change.Commit().Head;
            }
            var rebuilt = store.BuildPageIndex(next);
            Check(!rebuilt.Incremental && rebuilt.SharedPages == 0 && rebuilt.RewrittenPages == rebuilt.Pages && rebuilt.Pages == 2 &&
                rebuilt.Generation == next, "a damaged parent leaf rebuilds the whole index");
            Check(Listed(next).SequenceEqual(Children()) && Read(next, Path.Combine(Rows, "f0005")) == "changed" &&
                Read(next, "zzz/tail") == "omega", "the rebuilt index serves the current generation");

            GenerationId later;
            using (var change = store.BeginChanges("main", next))
            {
                change.Write(Path.Combine(Rows, "f0006"), "again"u8);
                later = change.Commit().Head;
            }
            var updated = store.BuildPageIndex(later);
            Check(updated.Incremental && updated.RewrittenPages == 1 && updated.SharedPages == updated.Pages - 1,
                "a rebuilt index resumes incremental leaf replacement");
            Check(Listed(later).SequenceEqual(Children()) && Read(later, Path.Combine(Rows, "f0006")) == "again" &&
                Read(later, Path.Combine(Rows, "f0005")) == "changed", "the incrementally replaced leaf serves the changed row");

            File.WriteAllBytes(RootPath(later), Pack("garbage"u8.ToArray()));
            GenerationId third;
            using (var change = store.BeginChanges("main", later))
            {
                change.Write(Path.Combine(Rows, "f0007"), "final"u8);
                third = change.Commit().Head;
            }
            var fallback = store.BuildPageIndex(third);
            Check(!fallback.Incremental && fallback.SharedPages == 0 && fallback.RewrittenPages == fallback.Pages,
                "a damaged parent root rebuilds the whole index");
            Check(Listed(third).SequenceEqual(Children()) && Read(third, Path.Combine(Rows, "f0007")) == "final" &&
                Read(third, Path.Combine(Rows, "f0005")) == "changed", "the index rebuilt from a damaged root serves the generation");
        }
        Console.WriteLine("PASS Page integrity: corrupted roots, leaves and fences fall back to the v2 manifest");
    }
}
