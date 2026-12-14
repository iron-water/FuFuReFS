using FuFuReFS.Store;

internal static class MergeChecks
{
    public static void Run(string root)
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            Console.WriteLine("PASS " + message);
        }
        string P(string path) => Path.Combine(root, path);
        Directory.CreateDirectory(P("source"));
        File.WriteAllText(P("source/text"), "base");
        var s = SnapshotStore.Open(P("store"));
        var start = s.Initialize("main", P("source"));
        using var x = s.Fork(start, P("x"));
        using var y = s.Fork(start, P("y"));
        File.WriteAllText(P("x/text"), "ours");
        File.WriteAllText(P("y/text"), "theirs");
        var ours = x.Checkpoint().Id;
        var theirs = y.Checkpoint().Id;
        s.Publish(y, "main", start);
        var rules = new MergeRules().Add("**", MergeStrategy.ContentMerge);
        rules.ContentMerger = _ => throw new Exception("callback unexpectedly invoked");
        Check(rules.MaxContentBytes == 8388608, "8 MiB default cap");
        rules.MaxContentBytes = 4;
        Check(s.Publish(x, "main", theirs, rules).Plan?.ConflictCount == 1, "oversize input skips callback");
        rules.MaxContentBytes = 32;
        File.WriteAllBytes(P("x/text"), [1, 0, 2]);
        x.Checkpoint();
        Check(s.Publish(x, "main", theirs, rules).Plan?.GetEntry("text")?.Detail?.Contains("Binary") == true, "NUL input skips callback");
        File.WriteAllBytes(P("x/text"), [0xf0, 0x9f]);
        x.Checkpoint();
        Check(s.Publish(x, "main", theirs, rules).Plan?.ConflictCount == 1, "truncated UTF-8 skips callback");
        var undo = x.Restore(ours);
        rules.ContentMerger = i => { i.Output.Write(new byte[33]); return MergeOutput.Written; };
        Check(s.Publish(x, "main", theirs, rules).Plan?.HasConflicts == true && s.Head("main") == theirs,
            "oversized streamed result leaves head unchanged");
        rules.ContentMerger = i => { i.Output.WriteByte(1); throw new ApplicationException("merger failed"); };
        try { s.Publish(x, "main", theirs, rules); throw new Exception("expected callback failure"); }
        catch (ApplicationException) { Check(!Directory.EnumerateDirectories(P("store/generations"), "*.building").Any(), "failed callback leaves no staging directory"); }
        rules.ContentMerger = i =>
        {
            if (i.Base == null || i.Base.CanWrite || i.Ours.CanWrite || i.Theirs.CanWrite || i.Output.CanSeek) throw new Exception("stream permissions");
            i.Base.CopyTo(i.Output); i.Ours.CopyTo(i.Output); i.Theirs.CopyTo(i.Output);
            return MergeOutput.Written;
        };
        var result = s.Publish(x, "main", theirs, rules);
        using (var text = new StreamReader(s.OpenRead(result.Head, "text")))
            Check(result.Published && result.Plan?.ContentMergeCount == 1 && text.ReadToEnd() == "baseourstheirs" && s.PlanBackup().Files.Count > 0, "three read-only inputs and hashed streamed output");
        s.CreateBranch("drop", theirs);
        rules.ContentMerger = _ => MergeOutput.Delete;
        var deleted = s.Publish(x, "drop", theirs, rules);
        Check(deleted.Published && s.Manifest(deleted.Head).FileCount == 0, "content merger explicit delete");
        s.CreateBranch("zero", theirs);
        rules.ContentMerger = _ => MergeOutput.Written;
        var empty = s.Publish(x, "zero", theirs, rules);
        Check(empty.Published && s.Manifest(empty.Head).GetEntry("text")?.Length == 0, "empty output is a file");
        s.CreateBranch("race", theirs);
        using var winner = s.Fork("race", P("winner"));
        File.WriteAllText(P("winner/text"), "won");
        var won = winner.Checkpoint().Id;
        rules.ContentMerger = _ => s.Publish(winner, "race", theirs).Published ? MergeOutput.Written : throw new Exception("winner");
        var lost = s.Publish(x, "race", theirs, rules);
        Check(!lost.Published && lost.Head == won && s.CollectGarbage().Removed > 0, "late CAS loss leaves an unreferenced candidate for GC");
        x.Destroy(); y.Destroy(); winner.Destroy();
        s.CreateBranch("left", ours);
        s.CreateBranch("right", theirs);
        // Drop the pin created by Restore so the common ancestor is retained as metadata only.
        s.Unpin(undo.Id);
        s.CollectGarbage(new() { KeepLast = 1 });
        rules.ContentMerger = _ => throw new Exception("reclaimed base read");
        Check(s.GetRevision(start).DataReclaimed && s.PlanMerge(ours, theirs, rules).GetEntry("text")?.Detail?.Contains("reclaimed") == true,
            "reclaimed merge-base data becomes a conflict");
    }
}
