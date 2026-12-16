using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>
/// Generation-to-generation delta comparison checks. Every pair of a fixture store must answer what the
/// complete logical comparison answers, with deletions, restored values and hidden snapshot-only entries
/// included, and every declined fold must be observable in the result. The fixture uses an attached workspace
/// so that no generation carries a fork identity overlay on any platform.
/// </summary>
internal static class DeltaCompareChecks
{
    public static void Run(string root)
    {
        void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException("DeltaCompareChecks: " + name);
            Console.WriteLine("PASS " + name);
        }
        string P(string name) => Path.Combine(root, name);
        string R(params string[] parts) => Path.Combine(parts);

        // ------------------------------------------------------------ fixture on two overlapping chains
        string source = Directory.CreateDirectory(P("source")).FullName;
        Directory.CreateDirectory(R(source, "sub"));
        Directory.CreateDirectory(R(source, "drop"));
        File.WriteAllText(R(source, "app.txt"), "app0\n");
        File.WriteAllText(R(source, "gone.txt"), "gone0\n");
        File.WriteAllText(R(source, "keep.txt"), "keep0\n");
        File.WriteAllText(R(source, "sub", "deep.txt"), "deep0\n");
        File.WriteAllText(R(source, "drop", "x.txt"), "x0\n");
        File.WriteAllText(R(source, "drop", "y.txt"), "y0\n");
        var appStamp = File.GetLastWriteTimeUtc(R(source, "app.txt"));
        var goneStamp = File.GetLastWriteTimeUtc(R(source, "gone.txt"));
        string work = Directory.CreateDirectory(P("work")).FullName;
        CopyTree(source, work);

        var store = SnapshotStore.Open(P("store"), new() { CompactEvery = 4 });
        var r0 = store.Initialize("main", source);
        var revisions = new List<GenerationId> { r0 };
        using (var attached = store.Attach("main", work))
        {
            // The attach baseline binds live identities, so it changes only the volume file identity of every
            // entry and leaves all recorded values untouched.
            var baseline = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", r0).Published, "publish the attach baseline");
            revisions.Add(baseline);

            File.WriteAllText(R(work, "app.txt"), "app1\n");
            File.Delete(R(work, "gone.txt"));
            File.WriteAllText(R(work, "extra.txt"), "extra1\n");
            var edited = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", baseline).Published, "publish the first edit");
            revisions.Add(edited);

            // Every earlier edit is undone: app.txt and gone.txt return to the exact source entries and
            // extra.txt disappears again.
            File.WriteAllText(R(work, "app.txt"), "app0\n");
            File.SetLastWriteTimeUtc(R(work, "app.txt"), appStamp);
            File.WriteAllText(R(work, "gone.txt"), "gone0\n");
            File.SetLastWriteTimeUtc(R(work, "gone.txt"), goneStamp);
            File.Delete(R(work, "extra.txt"));
            var reverted = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", edited).Published, "publish the restored values");
            revisions.Add(reverted);

            Directory.Delete(R(work, "drop"), recursive: true);
            File.Move(R(work, "keep.txt"), R(work, "kept.txt"));
            var pruned = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", reverted).Published, "publish the subtree deletion and rename");
            revisions.Add(pruned);

            File.WriteAllText(R(work, "sub", "deep.txt"), "deep1\n");
            var compacted = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", pruned).Published, "publish the compacted root");
            revisions.Add(compacted);

            File.WriteAllText(R(work, "extra.txt"), "extra2\n");
            var above = attached.Checkpoint().Id;
            Check(store.Publish(attached, "main", compacted).Published, "publish above the compacted root");
            revisions.Add(above);
        }
        var baselineId = revisions[1];
        var (b1, b2, b3, b4, b5) = (revisions[2], revisions[3], revisions[4], revisions[5], revisions[6]);
        Check(revisions.Select(id => store.GetRevision(id).Depth).SequenceEqual([0, 1, 2, 3, 0, 1, 2]) &&
            store.GetRevision(b3).StorageParent is null && store.GetRevision(b1).StorageParent == baselineId,
            "compaction shapes two overlapping storage chains");

        // ------------------------------------------------------------ every ordered pair matches DiffLogical
        foreach (var from in revisions)
        foreach (var to in revisions)
        {
            var delta = store.DiffLogicalDelta(from, to);
            var complete = store.DiffLogical(from, to);
            var hidden = store.DiffLogicalDelta(from, to, new() { IncludeSnapshotOnly = true });
            Check(delta.Changes.SequenceEqual(complete) && delta.From == from && delta.To == to &&
                hidden.Changes.SequenceEqual(store.DiffLogical(from, to, includeSnapshotOnly: true)) &&
                (delta.Mode == GenerationDeltaMode.Delta) == (delta.Fallback == GenerationDeltaFallback.None) &&
                (delta.Mode != GenerationDeltaMode.Full || delta.FallbackReason is { Length: > 0 }),
                $"pair {from.Value[..8]}->{to.Value[..8]} matches the complete comparison ({delta.Mode}, {delta.Fallback}, {delta.Changes.Count} changes)");
        }

        // ------------------------------------------------------------ the fold uses the change paths only
        var overlap = store.DiffLogicalDelta(r0, b2);
        Check(overlap is { Mode: GenerationDeltaMode.Delta, Fallback: GenerationDeltaFallback.None, FallbackReason: null } &&
            overlap.CommonAncestor == r0 && overlap.FromGenerations == 0 && overlap.ToGenerations == 3 && overlap.FoldedPaths > 0,
            "an overlapping chain folds both ends down to their shared root");
        var split = store.DiffLogicalDelta(baselineId, b2);
        Check(split is { Mode: GenerationDeltaMode.Delta } && split.CommonAncestor == baselineId &&
            split.FromGenerations == 0 && split.ToGenerations == 2,
            "the common ancestor is found at its storage depth on both chains");
        var siblings = store.DiffLogicalDelta(b1, b2);
        Check(siblings is { Mode: GenerationDeltaMode.Delta, FromGenerations: 0, ToGenerations: 1 } && siblings.CommonAncestor == b1,
            "one end being the storage ancestor of the other folds a single generation");
        var neighbouring = store.DiffLogicalDelta(b3, b4);
        Check(neighbouring is { Mode: GenerationDeltaMode.Delta, FromGenerations: 0, ToGenerations: 1, FoldedPaths: 1 } &&
            neighbouring.CommonAncestor == b3 && neighbouring.Changes.Select(c => c.RelativePath).SequenceEqual([R("sub", "deep.txt")]),
            "neighbouring generations fold only their changed names");
        var rootAgain = store.DiffLogicalDelta(r0, r0);
        Check(rootAgain is { Mode: GenerationDeltaMode.Delta, FoldedPaths: 0, FromGenerations: 0, ToGenerations: 0 } &&
            rootAgain.CommonAncestor == r0 && rootAgain.Changes.Count == 0,
            "a generation compared with itself folds nothing and reports nothing");
        var secondChain = store.DiffLogicalDelta(b3, b5);
        Check(secondChain is { Mode: GenerationDeltaMode.Delta, FromGenerations: 0, ToGenerations: 2 } &&
            secondChain.CommonAncestor == b3 && secondChain.Changes.SequenceEqual(store.DiffLogical(b3, b5)) &&
            secondChain.Changes.Select(c => c.RelativePath).SequenceEqual([R("extra.txt"), R("sub", "deep.txt")]),
            "the compacted root starts a second overlapping chain");

        // ------------------------------------------------------------ deletions and restored values
        var restored = store.DiffLogicalDelta(r0, b2);
        Check(restored is { Mode: GenerationDeltaMode.Delta } && restored.Changes.Count == 0 && restored.FoldedPaths >= 3 &&
            store.DiffLogical(r0, b2).Count == 0,
            "values restored to their ancestor entries cancel out of the folded change paths");
        var recreated = store.DiffLogicalDelta(b1, b2);
        Check(recreated.Changes.Select(c => c.RelativePath).SequenceEqual([R("app.txt"), R("extra.txt"), R("gone.txt")]) &&
            recreated.Changes[0] is { Before: { Kind: EntryKind.File }, After: { Kind: EntryKind.File } } &&
            recreated.Changes[1] is { Before: { Kind: EntryKind.File }, After: null } &&
            recreated.Changes[2] is { Before: null, After: { Kind: EntryKind.File } },
            "a deleted path re-created by the other end compares against the ancestor state");
        var deleted = store.DiffLogicalDelta(b2, b3);
        Check(deleted.Changes.Select(c => c.RelativePath).SequenceEqual(
                [R("drop"), R("drop", "x.txt"), R("drop", "y.txt"), R("keep.txt"), R("kept.txt")]) &&
            deleted.Changes.Single(c => c.RelativePath == R("drop", "y.txt")) is { Before: { Kind: EntryKind.File }, After: null } &&
            deleted.Changes.Single(c => c.RelativePath == R("drop")) is { Before: { Kind: EntryKind.Directory }, After: null } &&
            deleted.Changes.Single(c => c.RelativePath == R("kept.txt")) is { Before: null, After: { Kind: EntryKind.File } },
            "a deleted subtree and a rename report both sides of every name");
        var first = store.DiffLogicalDelta(r0, b1);
        Check(first.Changes.Select(c => c.RelativePath).SequenceEqual([R("app.txt"), R("extra.txt"), R("gone.txt")]) &&
            first.Changes[0] is { Before: { Kind: EntryKind.File }, After: { Kind: EntryKind.File } },
            "a folded generation reports modified, created and deleted paths in ordinal order");

        // ------------------------------------------------------------ observable fallback to the full comparison
        var disjoint = store.DiffLogicalDelta(b2, b3);
        Check(disjoint is { Mode: GenerationDeltaMode.Full, Fallback: GenerationDeltaFallback.DisjointStorageChains,
                CommonAncestor: null, FromGenerations: 0, ToGenerations: 0, FoldedPaths: 0 } &&
            disjoint.FallbackReason is { Length: > 0 } && disjoint.Changes.Count > 0 &&
            disjoint.Changes.SequenceEqual(store.DiffLogical(b2, b3)),
            "chains that never meet decline the fold and report the complete comparison");
        var otherSource = Directory.CreateDirectory(P("other-source")).FullName;
        File.WriteAllText(R(otherSource, "app.txt"), "other\n");
        var other = store.Initialize("other", otherSource);
        var foreign = store.DiffLogicalDelta(other, b2);
        Check(foreign is { Mode: GenerationDeltaMode.Full, Fallback: GenerationDeltaFallback.DisjointStorageChains,
                CommonAncestor: null } && foreign.Changes.SequenceEqual(store.DiffLogical(other, b2)) && foreign.Changes.Count > 0,
            "an independently initialized branch is disjoint from the first one");

        // ------------------------------------------------------------ cancellation and missing manifests
        try { store.DiffLogicalDelta(r0, b2, null, new CancellationToken(true)); throw new Exception("cancelled fold ran"); }
        catch (OperationCanceledException) { Check(true, "a cancelled request cancels the folded comparison"); }
        try { store.DiffLogicalDelta(b2, b3, null, new CancellationToken(true)); throw new Exception("cancelled fallback ran"); }
        catch (OperationCanceledException) { Check(true, "a cancelled request cancels the complete comparison too"); }
        var absent = new GenerationId(new string('0', 32));
        Exception? foldedFailure = null, completeFailure = null;
        try { store.DiffLogicalDelta(r0, absent); } catch (Exception error) { foldedFailure = error; }
        try { store.DiffLogical(r0, absent); } catch (Exception error) { completeFailure = error; }
        Check(foldedFailure is FileNotFoundException or DirectoryNotFoundException && completeFailure is not null &&
            foldedFailure.GetType() == completeFailure.GetType() && foldedFailure.Message == completeFailure.Message,
            "a missing generation manifest is reported exactly like the complete comparison");

        // ------------------------------------------------------------ restored file version cancels out
        {
            string restoreSource = Directory.CreateDirectory(P("restore-source")).FullName;
            File.WriteAllText(R(restoreSource, "doc.txt"), "doc0");
            File.WriteAllText(R(restoreSource, "stays.txt"), "stays0");
            string restoreWork = Directory.CreateDirectory(P("restore-work")).FullName;
            CopyTree(restoreSource, restoreWork);
            var restoreStore = SnapshotStore.Open(P("restore-store"));
            var q0 = restoreStore.Initialize("main", restoreSource);
            using var attached = restoreStore.Attach("main", restoreWork);
            var baseline = attached.Checkpoint().Id;
            Check(restoreStore.Publish(attached, "main", q0).Published, "publish the restore baseline");
            File.WriteAllText(R(restoreWork, "doc.txt"), "doc1");
            var edited = attached.Checkpoint().Id;
            Check(restoreStore.Publish(attached, "main", baseline).Published, "publish the edited file");
            var restoredHead = restoreStore.RestoreFile("main", edited, "doc.txt", q0);
            Check(restoredHead is { Published: true, Changed: true } && restoredHead.Head != edited, "restore commits a new generation");
            var afterRestore = restoreStore.DiffLogicalDelta(q0, restoredHead.Head);
            Check(afterRestore is { Mode: GenerationDeltaMode.Delta } && afterRestore.Changes.Count == 0 &&
                afterRestore.CommonAncestor == q0 && restoreStore.DiffLogical(q0, restoredHead.Head).Count == 0,
                "a file restored to its original version cancels out of the folded deltas");
            var undoRestore = restoreStore.DiffLogicalDelta(edited, restoredHead.Head);
            Check(undoRestore.Changes.Select(c => c.RelativePath).SequenceEqual(["doc.txt"]) &&
                undoRestore.Changes[0] is { Before: { Kind: EntryKind.File }, After: { Kind: EntryKind.File } } &&
                undoRestore.Changes.SequenceEqual(restoreStore.DiffLogical(edited, restoredHead.Head)),
                "the restore generation still reports the path against the generation it changed");
        }

        // ------------------------------------------------------------ snapshot-only entries
        {
            string snapSource = Directory.CreateDirectory(P("snap-source")).FullName;
            Directory.CreateDirectory(R(snapSource, "sealed"));
            File.WriteAllText(R(snapSource, "snap.txt"), "s0");
            File.WriteAllText(R(snapSource, "plain.txt"), "p0");
            File.WriteAllText(R(snapSource, "sealed", "inner.txt"), "i0");
            string snapWork = Directory.CreateDirectory(P("snap-work")).FullName;
            CopyTree(snapSource, snapWork);
            var snapStore = SnapshotStore.Open(P("snap-store"), new()
            {
                Policy = path => path is "snap.txt" or "sealed" ? EntryPolicy.SnapshotOnly : EntryPolicy.Track
            });
            var s0 = snapStore.Initialize("main", snapSource);
            using var attached = snapStore.Attach("main", snapWork);
            var baseline = attached.Checkpoint().Id;
            Check(snapStore.Publish(attached, "main", s0).Published, "publish the snapshot-only baseline");
            File.WriteAllText(R(snapWork, "snap.txt"), "s1");
            File.WriteAllText(R(snapWork, "sealed", "inner.txt"), "i1");
            File.WriteAllText(R(snapWork, "plain.txt"), "p1");
            var s1 = attached.Checkpoint().Id;
            Check(snapStore.Publish(attached, "main", baseline).Published, "publish the snapshot-only edits");
            var visible = snapStore.DiffLogicalDelta(baseline, s1);
            var everything = snapStore.DiffLogicalDelta(baseline, s1, new() { IncludeSnapshotOnly = true });
            Check(visible is { Mode: GenerationDeltaMode.Delta } && visible.CommonAncestor == baseline &&
                visible.Changes.SequenceEqual(snapStore.DiffLogical(baseline, s1)) &&
                visible.Changes.Select(c => c.RelativePath).SequenceEqual(["plain.txt"]),
                "snapshot-only entries stay hidden unless requested, like the complete comparison");
            Check(everything is { Mode: GenerationDeltaMode.Delta } &&
                everything.Changes.SequenceEqual(snapStore.DiffLogical(baseline, s1, includeSnapshotOnly: true)) &&
                everything.Changes.Select(c => c.RelativePath).SequenceEqual(["plain.txt", R("sealed", "inner.txt"), "snap.txt"]),
                "including snapshot-only entries reports them in the complete comparison order");
        }

        // ------------------------------------------------------------ unsorted legacy manifests
        {
            string legacy = Directory.CreateDirectory(P("legacy")).FullName;
            string platform = OperatingSystem.IsWindows() ? "Windows" : "Unix";
            File.WriteAllText(R(legacy, "format"), JsonSerializer.Serialize("FuFuReFS.Store/1/" + platform));
            var rootId = new GenerationId(Guid.NewGuid().ToString("N"));
            var deltaId = new GenerationId(Guid.NewGuid().ToString("N"));
            object Stored(TreeEntry entry) =>
                new { Entry = entry, Owner = rootId, Attributes = FileAttributes.Normal, Policy = EntryPolicy.Track };
            void Write(GenerationId id, GenerationId? parent, object[] updates, string[] removed)
            {
                var folder = Directory.CreateDirectory(R(legacy, "generations", id.Value));
                var old = new { Id = id, Parent = parent, Depth = parent == null ? 0 : 1, PolicyVersion = "1", Updates = updates, Removed = removed };
                using var data = new MemoryStream();
                using (var zip = new BrotliStream(data, CompressionLevel.Fastest, true)) JsonSerializer.Serialize(zip, old);
                using var manifest = File.Create(R(folder.FullName, "manifest.bin"));
                manifest.Write("FFGEN\x01"u8.ToArray());
                manifest.Write(SHA256.HashData(data.ToArray()));
                manifest.Write(data.ToArray());
            }
            // "wanted.txt" sorts after "m.txt" and "a.txt", so neither update list is in ordinal order.
            Write(rootId, null, [
                Stored(new TreeEntry("wanted.txt", EntryKind.File, 1, 637000000000000000L, Sha256: new string('A', 64))),
                Stored(new TreeEntry("m.txt", EntryKind.File, 1, 637000000000000000L, Sha256: new string('B', 64))),
                Stored(new TreeEntry("a.txt", EntryKind.File, 1, 637000000000000000L, Sha256: new string('C', 64)))
            ], []);
            Write(deltaId, rootId, [
                Stored(new TreeEntry("z.txt", EntryKind.File, 1, 637000000000000000L, Sha256: new string('E', 64))),
                Stored(new TreeEntry("m.txt", EntryKind.File, 2, 637000000000000001L, Sha256: new string('D', 64)))
            ], ["a.txt"]);
            var migrated = SnapshotStore.Open(legacy);
            var forward = migrated.DiffLogicalDelta(rootId, deltaId);
            Check(forward is { Mode: GenerationDeltaMode.Delta, FromGenerations: 0, ToGenerations: 1 } &&
                forward.CommonAncestor == rootId && forward.Changes.SequenceEqual(migrated.DiffLogical(rootId, deltaId)) &&
                forward.Changes.Select(c => c.RelativePath).SequenceEqual(["a.txt", "m.txt", "z.txt"]) &&
                forward.Changes[0] is { Before: { Kind: EntryKind.File }, After: null } &&
                forward.Changes[2] is { Before: null, After: { Kind: EntryKind.File } },
                "an unordered legacy delta folds to the same changes as the complete comparison");
            var backward = migrated.DiffLogicalDelta(deltaId, rootId);
            Check(backward is { Mode: GenerationDeltaMode.Delta, FromGenerations: 1, ToGenerations: 0 } &&
                backward.CommonAncestor == rootId && backward.Changes.SequenceEqual(migrated.DiffLogical(deltaId, rootId)) &&
                backward.Changes.Select(c => c.RelativePath).SequenceEqual(["a.txt", "m.txt", "z.txt"]) &&
                backward.Changes[0] is { Before: null, After: { Kind: EntryKind.File } },
                "the reverse direction folds the same unordered names");
        }

        // ------------------------------------------------------------ injected fork identity overlay
        {
            string overlaySource = Directory.CreateDirectory(P("overlay-source")).FullName;
            File.WriteAllText(R(overlaySource, "app.txt"), "app0\n");
            File.WriteAllText(R(overlaySource, "keep.txt"), "keep0\n");
            var overlayStore = SnapshotStore.Open(P("overlay-store"));
            var seed = overlayStore.Initialize("main", overlaySource);
            GenerationId changed;
            using (var overlayWork = overlayStore.Fork("main", P("overlay-work")))
            {
                File.WriteAllText(R(P("overlay-work"), "app.txt"), "app1\n");
                changed = overlayWork.Checkpoint().Id;
                Check(overlayStore.Publish(overlayWork, "main", seed).Published, "publish the overlay fixture");
            }
            Check(overlayStore.GetRevision(changed).StorageParent == seed && overlayStore.GetRevision(changed).Depth == 1,
                "the overlay fixture is one storage delta above its root");
            // The delta manifest is rewritten with a complete identity vector, exactly like a fork overlay
            // authored by a forked workspace: replaying it rebinds the file identity of every inherited entry.
            int slots = overlayStore.Manifest(seed).Entries.Count;
            var vector = new byte[16 * slots];
            var assigned = new List<Guid>();
            for (int i = 0; i < slots; i++)
            {
                var id = Guid.NewGuid();
                assigned.Add(id);
                id.ToByteArray().CopyTo(vector, 16 * i);
            }
            var rootId = Guid.NewGuid();
            string manifest = R(overlayStore.Root, "generations", changed.Value, "manifest.bin");
            File.SetAttributes(manifest, File.GetAttributes(manifest) & ~FileAttributes.ReadOnly);
            try
            {
                var document = JsonNode.Parse(ReadManifestPayload(manifest))!.AsObject();
                // The forked checkpoint recorded the inherited file's fresh volume identity as an update.
                // Dropping it leaves the name inherited, so the overlay rebinds it like every other
                // inherited name the overlay generation does not restate.
                var updates = document["Updates"]!.AsArray();
                foreach (var stale in updates.Where(item => item!["Entry"]!["RelativePath"]!.GetValue<string>() == "keep.txt").ToArray())
                    updates.Remove(stale);
                document["Fork"] = new JsonObject
                {
                    ["RootId"] = rootId.ToString(), ["Cursor"] = null, ["ParentIds"] = Convert.ToBase64String(vector)
                };
                File.WriteAllBytes(manifest, RebuildManifest(document.ToJsonString()));
            }
            finally { File.SetAttributes(manifest, File.GetAttributes(manifest) | FileAttributes.ReadOnly); }
            var overlay = overlayStore.DiffLogicalDelta(seed, changed);
            Check(overlay is { Mode: GenerationDeltaMode.Full, Fallback: GenerationDeltaFallback.ForkIdentityOverlay } &&
                overlay.FallbackReason is { Length: > 0 } && overlay.CommonAncestor == seed && overlay.FromGenerations == 0 &&
                overlay.Changes.SequenceEqual(overlayStore.DiffLogical(seed, changed)) &&
                overlay.Changes.Select(c => c.RelativePath).SequenceEqual(["app.txt"]),
                "a fork identity overlay declines the fold and the complete replay answers");
            // A generation above the overlay inherits its rebound identities, so only the complete replay
            // reports the identity an inherited entry carries when the other end removes it.
            GenerationId above;
            using (var lift = overlayStore.Fork(changed, P("overlay-above")))
            {
                File.Delete(R(P("overlay-above"), "keep.txt"));
                above = lift.Checkpoint().Id;
            }
            Check(overlayStore.GetRevision(above).StorageParent == changed, "the generation above the overlay is one storage delta");
            var inherited = overlayStore.DiffLogicalDelta(changed, above);
            Check(inherited is { Mode: GenerationDeltaMode.Full, Fallback: GenerationDeltaFallback.ForkIdentityOverlay } &&
                inherited.CommonAncestor == changed && inherited.Changes.SequenceEqual(overlayStore.DiffLogical(changed, above)) &&
                inherited.Changes.Single(c => c.RelativePath == "keep.txt") is { Before.FileId: { } rebound, After: null } &&
                rebound == assigned[1],
                "only the complete replay reports the identity an overlay rebinds on an inherited entry");
        }

        // ------------------------------------------------------------ forked workspace checkpoint
        {
            var forkStore = SnapshotStore.Open(P("fork-store"));
            var seed = forkStore.Initialize("main", source);
            using var forked = forkStore.Fork("main", P("fork-work"));
            File.WriteAllText(R(P("fork-work"), "app.txt"), "forked\n");
            var generation = forked.Checkpoint().Id;
            var probe = forkStore.DiffLogicalDelta(seed, generation);
            Check(probe.Changes.SequenceEqual(forkStore.DiffLogical(seed, generation)) &&
                probe.Changes.Select(c => c.RelativePath).SequenceEqual(["app.txt"]),
                "a forked checkpoint compares like the complete comparison");
            Check(probe.Mode == GenerationDeltaMode.Delta
                    ? probe.Fallback == GenerationDeltaFallback.None && probe.FallbackReason is null
                    : probe.Mode == GenerationDeltaMode.Full && probe.Fallback == GenerationDeltaFallback.ForkIdentityOverlay &&
                      probe.FallbackReason is { Length: > 0 },
                "a fork either folds honestly or reports its identity overlay fallback (" + probe.Mode + ", " + probe.Fallback + ")");
        }
    }

    // Same bytes, directories and write times, so an attached workspace starts equal to the source tree.
    private static void CopyTree(string source, string destination)
    {
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            File.WriteAllBytes(target, File.ReadAllBytes(file));
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
        }
    }

    // Reads the Brotli-compressed revision document of a stored manifest: six magic bytes, the digest of the
    // payload, then the payload itself.
    private static string ReadManifestPayload(string manifest)
    {
        byte[] raw = File.ReadAllBytes(manifest);
        using var payload = new MemoryStream(raw, 38, raw.Length - 38);
        using var brotli = new BrotliStream(payload, CompressionMode.Decompress);
        using var reader = new StreamReader(brotli);
        return reader.ReadToEnd();
    }

    // Writes the same manifest layout back so the stored revision stays checksum-valid.
    private static byte[] RebuildManifest(string document)
    {
        using var compressed = new MemoryStream();
        using (var brotli = new BrotliStream(compressed, CompressionLevel.Fastest, true))
            brotli.Write(System.Text.Encoding.UTF8.GetBytes(document));
        using var result = new MemoryStream();
        result.Write("FFGEN\x02"u8);
        result.Write(SHA256.HashData(compressed.ToArray()));
        result.Write(compressed.ToArray());
        return result.ToArray();
    }
}
