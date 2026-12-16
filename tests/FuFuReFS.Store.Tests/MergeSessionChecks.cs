using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

internal static class MergeSessionChecks
{
    public static void Run(string root)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            Console.WriteLine("PASS " + message);
        }

        static void Rejects<T>(Action action, string message) where T : Exception
        {
            try { action(); }
            catch (Exception error) when (error is T) { Console.WriteLine("PASS " + message); return; }
            catch (Exception error) { throw new Exception(message + " (threw " + error.GetType().Name + ": " + error.Message + ")"); }
            throw new Exception(message + " (no exception thrown)");
        }

        static string Read(SnapshotStore store, GenerationId id, string path)
        {
            using var reader = new StreamReader(store.OpenRead(id, path));
            return reader.ReadToEnd();
        }

        string docsA = Path.Combine("docs", "a.txt");
        string docsB = Path.Combine("docs", "b.txt");
        string inner = Path.Combine("kind", "inner");

        // Two branches that diverge on one file: one conflict, main advanced to our tip.
        (SnapshotStore Store, GenerationId Seed, GenerationId Head, GenerationId Source, string Area) Conflict(string name)
        {
            string area = Path.Combine(root, name);
            string source = Path.Combine(area, "source");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "conflict.txt"), "base");
            var store = SnapshotStore.Open(Path.Combine(area, "store"));
            var seed = store.Initialize("main", source);
            store.CreateBranch("feature", seed);
            GenerationId head, incoming;
            using (var mine = store.Fork("main", Path.Combine(area, "mine")))
            using (var theirs = store.Fork("feature", Path.Combine(area, "theirs")))
            {
                File.WriteAllText(Path.Combine(mine.Root, "conflict.txt"), "ours");
                File.WriteAllText(Path.Combine(theirs.Root, "conflict.txt"), "theirs");
                head = mine.Checkpoint().Id;
                incoming = theirs.Checkpoint().Id;
                Check(store.Publish(mine, "main", seed).Published && store.Publish(theirs, "feature", seed).Published,
                    name + ": advanced both branches");
            }
            return (store, seed, head, incoming, area);
        }

        // --- Conflicts, one-by-one resolution, export/restore, apply -------------------------------------------
        string area = Path.Combine(root, "conflicts");
        string source = Path.Combine(area, "source");
        Directory.CreateDirectory(Path.Combine(source, "docs"));
        File.WriteAllText(Path.Combine(source, "both.txt"), "base");
        File.WriteAllText(Path.Combine(source, "delmod.txt"), "base");
        File.WriteAllText(Path.Combine(source, "same.txt"), "base");
        File.WriteAllText(Path.Combine(source, "docs", "a.txt"), "base-a");
        File.WriteAllText(Path.Combine(source, "docs", "b.txt"), "base-b");
        File.WriteAllText(Path.Combine(source, "rule.txt"), "base-rule");
        var store = SnapshotStore.Open(Path.Combine(area, "store"));
        var seed = store.Initialize("main", source);
        store.CreateBranch("feature", seed);
        GenerationId mainHead, featureHead;
        using (var mine = store.Fork("main", Path.Combine(area, "mine")))
        using (var theirs = store.Fork("feature", Path.Combine(area, "theirs")))
        {
            File.WriteAllText(Path.Combine(mine.Root, "both.txt"), "ours");
            File.Delete(Path.Combine(mine.Root, "delmod.txt"));
            File.WriteAllText(Path.Combine(mine.Root, "same.txt"), "same");
            File.WriteAllText(Path.Combine(mine.Root, "docs", "a.txt"), "ours-a");
            File.WriteAllText(Path.Combine(mine.Root, "docs", "b.txt"), "ours-b");
            File.WriteAllText(Path.Combine(mine.Root, "rule.txt"), "ours-rule");
            File.WriteAllText(Path.Combine(theirs.Root, "both.txt"), "theirs");
            File.WriteAllText(Path.Combine(theirs.Root, "delmod.txt"), "theirs-mod");
            File.WriteAllText(Path.Combine(theirs.Root, "same.txt"), "same");
            File.WriteAllText(Path.Combine(theirs.Root, "docs", "a.txt"), "theirs-a");
            File.WriteAllText(Path.Combine(theirs.Root, "docs", "b.txt"), "theirs-b");
            File.WriteAllText(Path.Combine(theirs.Root, "rule.txt"), "theirs-rule");
            mainHead = mine.Checkpoint().Id;
            featureHead = theirs.Checkpoint().Id;
            Check(store.Publish(mine, "main", seed).Published && store.Publish(theirs, "feature", seed).Published &&
                store.Head("main") == mainHead && store.Head("feature") == featureHead, "divergent tips published");
        }

        var session = MergeSession.Open(store, "feature", "main", mainHead, featureHead);
        Check(session.Status == MergeSessionStatus.Open && session.Baseline == seed &&
            session.Head == mainHead && session.SourceHead == featureHead, "a session binds both tips and the merge base");
        Check(session.Pending.SequenceEqual(["both.txt", "delmod.txt", docsA, docsB, "rule.txt"]),
            "every divergent path is pending as a conflict in ordinal order");
        Check(session.Conflicts.Count == 5 && session.Conflicts.All(c => !string.IsNullOrEmpty(c.Detail)) &&
            session.Conflicts.Single(c => c.RelativePath == "delmod.txt") is { Ours: null, Theirs: not null },
            "conflicts carry the planner detail and both sides");
        var reference = store.PlanMerge(seed, mainHead, featureHead, new MergeRules());
        Check(reference.Entries.Count == session.Plan.Entries.Count &&
            reference.Entries.Zip(session.Plan.Entries).All(p =>
                p.First.RelativePath == p.Second.RelativePath && p.First.Strategy == p.Second.Strategy && p.First.Detail == p.Second.Detail),
            "without resolutions a session classifies exactly like PlanMerge");

        // Resolutions name one literal tree path; they are never rules, so they cannot act as globs.
        Rejects<ArgumentException>(() => session.Resolve("docs/*", MergeSessionAction.Ours), "a glob is not a resolution path");
        Rejects<ArgumentException>(() => session.Resolve("docs/a?.txt", MergeSessionAction.Ours), "a pattern is not a resolution path");
        Rejects<InvalidOperationException>(() => session.Resolve("same.txt", MergeSessionAction.Ours), "an automatic result cannot be overridden");
        Rejects<InvalidOperationException>(() => session.Resolve("missing.txt", MergeSessionAction.Ours), "a path outside the merge is rejected");
        Rejects<ArgumentException>(() => session.Resolve("both.txt", MergeSessionAction.Content), "ResolveContent owns explicit content");

        session.Resolve("both.txt", MergeSessionAction.Theirs);
        Check(session.Pending.SequenceEqual(["delmod.txt", docsA, docsB, "rule.txt"]) && session.Resolutions.Count == 1,
            "resolving one path decides exactly that path");
        Check(session.Plan.GetEntry("both.txt")?.Strategy == MergeStrategy.Theirs && session.Plan.GetEntry(docsB)?.Strategy == MergeStrategy.Conflict,
            "the plan reports the resolution and leaves its siblings pending");
        Rejects<InvalidOperationException>(() => session.Resolve("both.txt", MergeSessionAction.Ours), "a resolved path must be unresolved first");
        session.Unresolve("both.txt");
        Check(session.Pending.Count == 5 && session.Resolutions.Count == 0, "unresolving makes the path pending again");
        session.Resolve("both.txt", MergeSessionAction.Theirs);
        session.Resolve("delmod.txt", MergeSessionAction.Ours);
        Check(session.Pending.SequenceEqual([docsA, docsB, "rule.txt"]), "a second path resolves one at a time");

        // Export mid-way and continue from the restored session.
        string statePath = Path.Combine(area, "session.json");
        using (var file = File.Create(statePath)) session.Save(file);
        Check(!File.ReadAllText(statePath).Contains("ContentMerger", StringComparison.OrdinalIgnoreCase),
            "the exported state carries no executable callback");
        MergeSession resumed;
        using (var file = File.OpenRead(statePath)) resumed = MergeSession.Restore(store, file);
        Check(resumed.Status == MergeSessionStatus.Open && resumed.Pending.SequenceEqual([docsA, docsB, "rule.txt"]) &&
            resumed.Resolutions.Count == 2 && resumed.Baseline == seed && resumed.Head == mainHead && resumed.SourceHead == featureHead &&
            resumed.Rules.Rules.Count == 0, "a restored session continues where the export stopped");
        Check(resumed.Plan.GetEntry("both.txt")?.Strategy == MergeStrategy.Theirs && resumed.Plan.GetEntry(docsA)?.Strategy == MergeStrategy.Conflict,
            "restored resolutions are replayed onto the classification");

        // Restored state is validated, not trusted.
        var exported = resumed.Export();
        Check(exported.Resolutions.Length == 2 && exported.Resolutions[0].Path == "both.txt", "export orders resolutions by path");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with { Version = 99 }), "an unknown state version is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Resolutions = [.. exported.Resolutions, new MergeSessionResolution("same.txt", MergeSessionAction.Ours)],
        }), "a resolution for a path that is not a conflict is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Baseline = mainHead,
        }), "a state bound to another merge base is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Resolutions = [new MergeSessionResolution("both.txt", MergeSessionAction.Theirs), new MergeSessionResolution("BOTH.txt", MergeSessionAction.Ours)],
        }), "a second resolution for the same path is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Resolutions = [new MergeSessionResolution("both.txt", MergeSessionAction.Theirs) { Content = [1, 2, 3], Sha256 = new string('0', 64), Length = 3 }],
        }), "a side resolution that carries content is rejected");
        byte[] tampered = [1, 2, 4];
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Resolutions = [new MergeSessionResolution(docsA, MergeSessionAction.Content, Convert.ToHexString(SHA256.HashData([1, 2, 3])), 3) { Content = tampered }],
        }), "explicit content that disagrees with its digest is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(store, exported with
        {
            Rules = [new MergeRule("../outside.txt", MergeStrategy.Ours)],
        }), "an invalid rule pattern in the state is rejected");

        var blocked = resumed.Apply(_ => throw new Exception("a content merger is never called while conflicts remain"));
        Check(!blocked.Published && blocked.Head == mainHead && blocked.Plan?.HasConflicts == true && store.Head("main") == mainHead,
            "unresolved conflicts are never published");

        byte[] explicitContent = Encoding.UTF8.GetBytes("explicit");
        resumed.ResolveContent("docs/a.txt", explicitContent); // '/' normalizes to the stored tree path
        Check(resumed.Pending.SequenceEqual([docsB, "rule.txt"]) && resumed.Plan.GetEntry(docsA)?.Strategy == MergeStrategy.ContentMerge &&
            resumed.Plan.GetEntry(docsA)?.ResultKind == EntryKind.File, "explicit content resolves a conflict as a regular file");
        resumed.Resolve(docsB, MergeSessionAction.Ours);
        resumed.Resolve("rule.txt", MergeSessionAction.Theirs);
        Check(resumed.Pending.Count == 0 && resumed.Conflicts.Count == 0, "all conflicts are resolved one at a time");

        var applied = resumed.Apply(_ => throw new Exception("explicit content never calls the content merger"));
        Check(applied.Published && applied.Head != mainHead && store.Head("main") == applied.Head, "a fully resolved session publishes");
        Check(applied.Plan?.ConflictCount == 0 && applied.Plan?.ContentMergeCount == 1 &&
            resumed.Status == MergeSessionStatus.Applied, "explicit content is reported as one content merge and the session is terminal");
        Check(Read(store, applied.Head, "both.txt") == "theirs", "the theirs resolution wins its path");
        Check(store.Manifest(applied.Head).GetEntry("delmod.txt") == null, "the ours resolution deletes a path theirs modified");
        Check(Read(store, applied.Head, "same.txt") == "same", "agreed content is kept once");
        Check(Read(store, applied.Head, docsA) == "explicit" &&
            store.Manifest(applied.Head).GetEntry(docsA)?.Sha256 == Convert.ToHexString(SHA256.HashData(explicitContent)),
            "explicit content is published verbatim and hashed into the manifest");
        Check(Read(store, applied.Head, docsB) == "ours-b" && Read(store, applied.Head, "rule.txt") == "theirs-rule",
            "side resolutions keep the content of the winning side");
        var revision = store.GetRevision(applied.Head);
        Check(revision.LogicalParents.Count == 2 && revision.LogicalParents[0] == mainHead && revision.LogicalParents[1] == featureHead,
            "the merged generation records both tips as parents");
        Rejects<InvalidOperationException>(() => resumed.Apply(), "an applied session cannot be retried");
        Rejects<InvalidOperationException>(() => resumed.Resolve("rule.txt", MergeSessionAction.Ours), "an applied session refuses resolutions");
        Rejects<InvalidOperationException>(() => resumed.Export(), "an applied session cannot be exported");

        // --- Rule content merges: no stored callback, a supplied merger and retry after a declined path ------
        var content = Conflict("content");
        var contentRules = new MergeRules();
        contentRules.Add("conflict.txt", MergeStrategy.ContentMerge);
        contentRules.MaxContentBytes = 32;
        var merge = MergeSession.Open(content.Store, "feature", "main", content.Head, content.Source, contentRules);
        Check(merge.Pending.Count == 0 && merge.ContentMerges.SequenceEqual(["conflict.txt"]) &&
            merge.Rules.ContentMerger == null && merge.Rules.Rules.Count == 1, "a rule content merge needs no explicit resolution and stores no callback");
        var noMerger = merge.Apply();
        Check(!noMerger.Published && content.Store.Head("main") == content.Head && merge.Status == MergeSessionStatus.Open &&
            noMerger.Plan?.GetEntry("conflict.txt")?.Detail?.Contains("content merger") == true,
            "a rule content merge without a merger publishes nothing");
        var referenceRules = new MergeRules();
        referenceRules.Add("conflict.txt", MergeStrategy.ContentMerge);
        referenceRules.MaxContentBytes = 32;
        referenceRules.ContentMerger = _ => throw new Exception("planning never invokes the merger");
        Check(content.Store.PlanMerge(content.Seed, content.Head, content.Source, referenceRules).GetEntry("conflict.txt")?.Strategy ==
            MergeStrategy.ContentMerge && merge.Plan.GetEntry("conflict.txt")?.Strategy == MergeStrategy.ContentMerge,
            "a content-merge rule classifies exactly like PlanMerge");
        var declined = merge.Apply(_ => MergeOutput.Conflict);
        Check(!declined.Published && content.Store.Head("main") == content.Head && merge.Status == MergeSessionStatus.Open &&
            declined.Plan?.GetEntry("conflict.txt")?.Strategy == MergeStrategy.Conflict, "a declined path rejects the candidate and leaves the session open");
        var concatenated = merge.Apply(input =>
        {
            input.Base!.CopyTo(input.Output);
            input.Ours.CopyTo(input.Output);
            input.Theirs.CopyTo(input.Output);
            return MergeOutput.Written;
        });
        Check(concatenated.Published && Read(content.Store, concatenated.Head, "conflict.txt") == "baseourstheirs",
            "the supplied merger runs after every conflict is resolved and publishes its output");
        Rejects<InvalidOperationException>(() => merge.Apply(_ => MergeOutput.Written), "an applied session cannot be applied again");

        // --- Both tips are re-verified; abandon and recovery are explicit -------------------------------------
        var stale = Conflict("stale");
        var moved = MergeSession.Open(stale.Store, "feature", "main", stale.Head, stale.Source);
        moved.Resolve("conflict.txt", MergeSessionAction.Ours);
        Rejects<InvalidOperationException>(() => MergeSession.Open(stale.Store, "feature", "main", stale.Source, stale.Source),
            "opening against the wrong destination tip fails");
        using (var mover = stale.Store.Fork("main", Path.Combine(stale.Area, "mover")))
        {
            File.WriteAllText(Path.Combine(mover.Root, "later.txt"), "later");
            var next = mover.Checkpoint().Id;
            Check(stale.Store.Publish(mover, "main", stale.Head).Published && stale.Store.Head("main") == next, "moved the destination branch");
            var lost = moved.Apply();
            Check(!lost.Published && lost.Head == next && moved.Status == MergeSessionStatus.Open && stale.Store.Head("main") == next,
                "a moved destination fails the compare-and-swap and reports the observed head");
            Rejects<InvalidOperationException>(() => moved.Resolve("conflict.txt", MergeSessionAction.Theirs),
                "a moved destination blocks further resolutions");
            Rejects<InvalidOperationException>(() => MergeSession.Restore(stale.Store, moved.Export()),
                "a moved destination blocks restoring the state");
            moved.Abandon();
            moved.Abandon();
            Check(moved.Status == MergeSessionStatus.Abandoned && moved.Resolutions.Count == 1 && stale.Store.Head("main") == next,
                "abandoning publishes nothing and keeps the record for a report");
            Rejects<InvalidOperationException>(() => moved.Apply(), "an abandoned session refuses publication");
            Rejects<InvalidOperationException>(() => moved.Resolve("conflict.txt", MergeSessionAction.Ours), "an abandoned session refuses resolutions");
            Rejects<InvalidOperationException>(() => moved.Export(), "an abandoned session cannot be exported");
        }

        var staleSource = Conflict("stale-source");
        var watching = MergeSession.Open(staleSource.Store, "feature", "main", staleSource.Head, staleSource.Source);
        watching.Resolve("conflict.txt", MergeSessionAction.Theirs);
        using (var mover = staleSource.Store.Fork("feature", Path.Combine(staleSource.Area, "mover")))
        {
            File.WriteAllText(Path.Combine(mover.Root, "extra.txt"), "extra");
            var next = mover.Checkpoint().Id;
            Check(staleSource.Store.Publish(mover, "feature", staleSource.Source).Published, "moved the source branch");
            var lost = watching.Apply();
            Check(!lost.Published && lost.Head == staleSource.Head && staleSource.Store.Head("main") == staleSource.Head,
                "a moved source fails the compare-and-swap and leaves the destination alone");
            Rejects<InvalidOperationException>(() => watching.Resolve("conflict.txt", MergeSessionAction.Ours),
                "a moved source blocks further resolutions");
            Rejects<InvalidOperationException>(() => MergeSession.Restore(staleSource.Store, watching.Export()),
                "a moved source blocks restoring the state");
        }

        var policy = Conflict("policy");
        var upgraded = SnapshotStore.Open(Path.Combine(policy.Area, "store"), new StoreOptions { PolicyVersion = "2" });
        Rejects<InvalidOperationException>(() => MergeSession.Open(upgraded, "feature", "main", policy.Head, policy.Source),
            "a changed path policy fails closed");

        // --- Reset, explicit content limits and content normalization -----------------------------------------
        var resetting = Conflict("reset");
        var resettable = MergeSession.Open(resetting.Store, "feature", "main", resetting.Head, resetting.Source);
        resettable.Resolve("conflict.txt", MergeSessionAction.Ours);
        Rejects<InvalidOperationException>(() => resettable.ResolveContent("conflict.txt", "custom"u8),
            "a resolved path refuses explicit content until it is unresolved");
        Check(resettable.Reset().Pending.Count == 1 && resettable.Resolutions.Count == 0, "reset drops every recorded resolution");
        Rejects<ArgumentOutOfRangeException>(() => resettable.ResolveContent("conflict.txt", new byte[8 * 1024 * 1024 + 1]),
            "explicit content beyond MaxContentBytes is rejected");
        resettable.ResolveContent("conflict.txt", "custom"u8);
        Check(resettable.Pending.Count == 0 && resettable.Export().Resolutions[0] is { Action: MergeSessionAction.Content, Length: 6 } &&
            resettable.Export().Resolutions[0].Content!.SequenceEqual("custom"u8), "explicit content is exported verbatim");
        var custom = resettable.Apply();
        Check(custom.Published && Read(resetting.Store, custom.Head, "conflict.txt") == "custom", "explicit content resolves a whole-file conflict");

        // --- A kind conflict covers its subtree; a winning file forces the subtree to be resolved explicitly --
        (SnapshotStore Store, GenerationId Head, GenerationId Source) KindConflict(string name)
        {
            string kindArea = Path.Combine(root, name);
            string kindSource = Path.Combine(kindArea, "source");
            Directory.CreateDirectory(kindSource);
            File.WriteAllText(Path.Combine(kindSource, "kind"), "base");
            var kindStore = SnapshotStore.Open(Path.Combine(kindArea, "store"));
            var kindSeed = kindStore.Initialize("main", kindSource);
            kindStore.CreateBranch("feature", kindSeed);
            GenerationId head, incoming;
            using (var mine = kindStore.Fork("main", Path.Combine(kindArea, "mine")))
            using (var theirs = kindStore.Fork("feature", Path.Combine(kindArea, "theirs")))
            {
                File.WriteAllText(Path.Combine(mine.Root, "kind"), "ours");
                File.Delete(Path.Combine(theirs.Root, "kind"));
                Directory.CreateDirectory(Path.Combine(theirs.Root, "kind"));
                File.WriteAllText(Path.Combine(theirs.Root, "kind", "inner"), "theirs-inner");
                head = mine.Checkpoint().Id;
                incoming = theirs.Checkpoint().Id;
                Check(kindStore.Publish(mine, "main", kindSeed).Published && kindStore.Publish(theirs, "feature", kindSeed).Published,
                    name + ": advanced both branches");
            }
            return (kindStore, head, incoming);
        }

        var directory = KindConflict("kind-directory");
        var takeTheirs = MergeSession.Open(directory.Store, "feature", "main", directory.Head, directory.Source);
        Check(takeTheirs.Pending.SequenceEqual(["kind", inner]), "a kind conflict also blocks the subtree it covers");
        takeTheirs.Resolve("kind", MergeSessionAction.Theirs);
        Check(takeTheirs.Pending.Count == 0 && takeTheirs.Plan.GetEntry(inner)?.Strategy == MergeStrategy.Theirs,
            "resolving the ancestor reclassifies its subtree");
        var directoryResult = takeTheirs.Apply();
        Check(directoryResult.Published && directory.Store.Manifest(directoryResult.Head).GetEntry("kind")?.Kind == EntryKind.Directory &&
            Read(directory.Store, directoryResult.Head, inner) == "theirs-inner", "their directory and subtree win the merge");

        var kindFile = KindConflict("kind-file");
        var keepOurs = MergeSession.Open(kindFile.Store, "feature", "main", kindFile.Head, kindFile.Source);
        keepOurs.Resolve("kind", MergeSessionAction.Ours);
        Check(keepOurs.Pending.SequenceEqual([inner]) && keepOurs.Conflicts[0].Detail?.Contains("not a directory") == true,
            "a file resolution forces the covered subtree back into conflict");
        Rejects<InvalidOperationException>(() => keepOurs.Resolve(inner, MergeSessionAction.Theirs),
            "a subtree entry cannot take the side that created it below a winning file");
        keepOurs.Resolve(inner, MergeSessionAction.Ours);
        var fileResult = keepOurs.Apply();
        Check(fileResult.Published && kindFile.Store.Manifest(fileResult.Head).GetEntry("kind")?.Kind == EntryKind.File &&
            kindFile.Store.Manifest(fileResult.Head).GetEntry(inner) == null && Read(kindFile.Store, fileResult.Head, "kind") == "ours",
            "our file wins and the other subtree is dropped by an explicit resolution");

        // --- A content merger that publishes during Apply loses the compare-and-swap --------------------------
        var race = Conflict("race");
        var racing = MergeSession.Open(race.Store, "feature", "main", race.Head, race.Source, new MergeRules().Add("conflict.txt", MergeStrategy.ContentMerge));
        using (var winner = race.Store.Fork("main", Path.Combine(race.Area, "winner")))
        {
            var lost = racing.Apply(input =>
            {
                File.WriteAllText(Path.Combine(winner.Root, "conflict.txt"), "won");
                var won = winner.Checkpoint().Id;
                if (!race.Store.Publish(winner, "main", race.Head).Published) throw new Exception("the competing publish failed");
                input.Ours.CopyTo(input.Output);
                return MergeOutput.Written;
            });
            Check(!lost.Published && lost.Head == race.Store.Head("main") && race.Store.Head("main") != race.Head &&
                racing.Status == MergeSessionStatus.Open, "a publication that lands during the callback wins the compare-and-swap");
            Check(race.Store.CollectGarbage().Removed > 0, "the losing candidate is left unreferenced for collection");
            var latest = race.Store.Head("main");
            var retry = MergeSession.Open(race.Store, "feature", "main", latest, race.Source);
            Check(retry.Pending.SequenceEqual(["conflict.txt"]), "a fresh session against the new tips re-plans the merge");
            retry.Resolve("conflict.txt", MergeSessionAction.Theirs);
            var done = retry.Apply();
            Check(done.Published && Read(race.Store, done.Head, "conflict.txt") == "theirs" && race.Store.Head("main") == done.Head,
                "a fresh session against the new tips completes the merge");
        }

        // --- Session rules decide paths declaratively; the callback they carry is never stored --------------
        var ruled = Conflict("rules");
        var ruleTable = new MergeRules();
        ruleTable.Add("conflict.txt", MergeStrategy.Theirs);
        ruleTable.ContentMerger = _ => MergeOutput.Conflict;
        ruleTable.AuditMetadata = new CommitMetadata { Caller = "merge-session-checks", Message = "audit" };
        var ruledSession = MergeSession.Open(ruled.Store, "feature", "main", ruled.Head, ruled.Source, ruleTable);
        Check(ruledSession.Pending.Count == 0 && ruledSession.Rules.ContentMerger == null && ruledSession.Rules.Rules.Count == 1 &&
            ruledSession.Rules.AuditMetadata?.Caller == "merge-session-checks" &&
            ruledSession.Plan.GetEntry("conflict.txt")?.Strategy == MergeStrategy.Theirs,
            "session rules decide a path declaratively and keep their audit metadata without the callback");
        var ruledState = ruledSession.Export();
        var restoredRules = MergeSession.Restore(ruled.Store, ruledState);
        Check(restoredRules.Rules.AuditMetadata?.Message == "audit" &&
            restoredRules.Plan.GetEntry("conflict.txt")?.Strategy == MergeStrategy.Theirs,
            "a restored session keeps the declarative rules and audit metadata of its state");
        Rejects<InvalidDataException>(() => MergeSession.Restore(ruled.Store, ruledState with { AuditMetadata = new CommitMetadata() }),
            "empty audit metadata in the state is rejected");
        Rejects<InvalidDataException>(() => MergeSession.Restore(ruled.Store, ruledState with
        {
            AuditMetadata = new CommitMetadata { Caller = " padded" },
        }), "malformed audit metadata in the state is rejected");
        var ruledResult = ruledSession.Apply();
        Check(ruledResult.Published && Read(ruled.Store, ruledResult.Head, "conflict.txt") == "theirs" &&
            ruled.Store.Head("main") == ruledResult.Head, "a session rule resolves a path without an explicit resolution");

        // --- Fast-forward and no-op sessions keep the shortcut semantics of MergeBranches --------------------
        string forwardArea = Path.Combine(root, "forward");
        string forwardSource = Path.Combine(forwardArea, "source");
        Directory.CreateDirectory(forwardSource);
        File.WriteAllText(Path.Combine(forwardSource, "a.txt"), "base");
        var forwardStore = SnapshotStore.Open(Path.Combine(forwardArea, "store"));
        var forwardSeed = forwardStore.Initialize("main", forwardSource);
        forwardStore.CreateBranch("feature", forwardSeed);
        GenerationId ahead;
        using (var aheadWriter = forwardStore.Fork("feature", Path.Combine(forwardArea, "theirs")))
        {
            File.WriteAllText(Path.Combine(aheadWriter.Root, "a.txt"), "theirs");
            ahead = aheadWriter.Checkpoint().Id;
            Check(forwardStore.Publish(aheadWriter, "feature", forwardSeed).Published, "advanced the source branch only");
        }
        var forward = MergeSession.Open(forwardStore, "feature", "main", forwardSeed, ahead);
        Check(forward.Pending.Count == 0 && forward.Plan.Entries.Count == 0 && forward.Baseline == forwardSeed,
            "a fast-forward session has an empty plan");
        var forwarded = forward.Apply();
        Check(forwarded.Published && forwarded.Head == ahead && forwardStore.Head("main") == ahead &&
            Read(forwardStore, ahead, "a.txt") == "theirs", "a fast-forward session publishes the source tip unchanged");
        var noop = MergeSession.Open(forwardStore, "main", "feature", ahead, ahead);
        var unchanged = noop.Apply();
        Check(unchanged.Published && unchanged.Head == ahead && forwardStore.Head("feature") == ahead,
            "a source that is already an ancestor publishes nothing");
    }
}
