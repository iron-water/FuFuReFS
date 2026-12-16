using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

/// <summary>Current access and streaming edits: LogicalWorkspace.CurrentManifest, OpenCurrentRead, WriteCurrent and
/// PublishAndRelease in logical and live mode, plus ChangeSet WriteStream, AppendStream, EditAll, ReplaceLines
/// and overwriting Copy. Caller owns and deletes <c>root</c>, which must not exist yet.</summary>
internal static class WorkspaceAccessChecks
{
    public static void Run(string root)
    {
        string basis = Directory.CreateDirectory(root).FullName;
        Logical(Path.Combine(basis, "logical"));
        Batch(Path.Combine(basis, "batch"));
        Live(Path.Combine(basis, "live"));
    }

    private static void Logical(string root)
    {
        var (store, seed) = Setup(root, ("a.txt", "alpha\nbeta\n"), ("b.txt", "keep\n"));
        using var view = store.OpenLogicalWorkspace("main");
        using (var read = view.OpenCurrentRead("a.txt")) using (var reader = new StreamReader(read))
            Check(!read.CanWrite && reader.ReadToEnd() == "alpha\nbeta\n" && view.Head == seed &&
                view.CurrentManifest().GetEntry("a.txt")?.Length == 11 && view.Manifest().FileCount == 2,
                "logical current reads are read-only and CurrentManifest observes the head");
        Check(Capture(() => view.OpenCurrentRead("missing.txt")) is FileNotFoundException, "current reads refuse absent files");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Check(Capture(() => view.WriteCurrent("a.txt", new MemoryStream(Utf8("never")), cancel.Token)) is OperationCanceledException && view.Head == seed && Text(view.OpenCurrentRead("a.txt")) == "alpha\nbeta\n", "a cancelled logical WriteCurrent publishes nothing");
        view.WriteCurrent("a.txt", new MemoryStream(Utf8("written\n")));
        var written = store.Head("main");
        Check(written != seed && view.Head == written && view.CurrentManifest().GetEntry("a.txt")?.Length == 8 && Text(view.OpenCurrentRead("a.txt")) == "written\n", "logical WriteCurrent publishes one transaction and follows the head");
        using var rival = store.BeginChanges("main", written);
        rival.Write("b.txt", Utf8("rival\n"));
        Check(rival.Commit().Published, "a rival batch advances the branch");
        Check(Capture(() => view.WriteCurrent("a.txt", new MemoryStream(Utf8("stale\n")))) is WorkspacePublishConflictException stale && stale.Expected == written && stale.Actual == store.Head("main") && view.Head == written && Text(view.OpenCurrentRead("a.txt")) == "written\n", "a stale logical WriteCurrent reports a conflict and publishes nothing");
        Check(Capture(() => view.PublishAndRelease()) is InvalidOperationException, "PublishAndRelease requires a materialized workspace");
        Check(view.Refresh() == store.Head("main") && Text(view.OpenCurrentRead("a.txt")) == "written\n", "refreshing observes the rival head without losing published bytes");
    }

    private static void Batch(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "source", "dir"));
        var (store, seed) = Setup(root, ("a.txt", "alpha\nbeta\ngamma\n"), ("b.txt", "aaaa-aaaa"), ("c.txt", "line1\nline2\nline3\nline4\n"), ("d.txt", "delta"), ("e.txt", "old"));
        byte[] bytes = Utf8("stream"), tail = Utf8("-tail");
        var input = new MemoryStream(bytes);
        var extra = new MemoryStream(tail);
        using var batch = store.BeginChanges("main", seed);
        batch.WriteStream("new.txt", input);
        batch.AppendStream("new.txt", extra);
        batch.AppendStream("b.txt", new MemoryStream(Utf8("-aa")));
        batch.EditAll("b.txt", "aa", "b");
        batch.ReplaceLines("a.txt", 2, 3, "BETA\n");
        batch.ReplaceLines("c.txt", 3, 4, "tail\n");
        batch.Copy("d.txt", "e.txt", overwrite: true);
        Array.Fill(bytes, (byte)'!');
        Array.Fill(tail, (byte)'?');
        input.Dispose(); extra.Dispose();
        var published = batch.Commit();
        var head = published.Head;
        Check(published.Published && head != seed && store.Head("main") == head && Text(store.OpenRead(head, "new.txt")) == "stream-tail" && Text(store.OpenRead(head, "b.txt")) == "bb-bb-b" && Text(store.OpenRead(head, "a.txt")) == "alpha\nBETA\n" && Text(store.OpenRead(head, "c.txt")) == "line1\nline2\ntail\n" && Text(store.OpenRead(head, "e.txt")) == "delta" && Text(store.OpenRead(head, "d.txt")) == "delta" && store.Manifest(head).GetEntry("dir") is { Kind: EntryKind.Directory }, "streams freeze at call time and mixed operations apply in order");
        Rejects<FileNotFoundException>(store, head, "AppendStream requires an existing file", b => b.AppendStream("missing.txt", new MemoryStream(Utf8("x"))));
        Rejects<IOException>(store, head, "Copy without overwrite refuses an existing file", b => b.Copy("d.txt", "e.txt", overwrite: false));
        Rejects<IOException>(store, head, "overwriting Copy still refuses a directory", b => b.Copy("d.txt", "dir", overwrite: true));
        Rejects<NotSupportedException>(store, head, "EditAll respects maxBytes", b => b.EditAll("b.txt", "b", "z", maxBytes: 1));
        Rejects<NotSupportedException>(store, head, "ReplaceLines respects maxBytes", b => b.ReplaceLines("b.txt", 1, 1, "z\n", maxBytes: 1));
        Rejects<ArgumentOutOfRangeException>(store, head, "ReplaceLines requires one-based lines", b => b.ReplaceLines("a.txt", 0, 1, "z\n"));
        Rejects<InvalidDataException>(store, head, "EditAll without a match refuses the whole batch", b => b.EditAll("a.txt", "zzz", "x"));
    }

    private static void Live(string root)
    {
        var (store, seed) = Setup(root, ("a.txt", "base\n"), ("b.txt", "keep\n"));
        using var view = store.OpenLogicalWorkspace("main");
        string work = Path.Combine(root, "work");
        view.GetExecutionRoot(work);
        File.WriteAllText(Path.Combine(work, "a.txt"), "local\n");
        Check(view.CurrentManifest().GetEntry("a.txt")?.Length == 6 && view.Head == seed && store.Head("main") == seed && Text(view.OpenCurrentRead("a.txt")) == "local\n", "live CurrentManifest and OpenCurrentRead serve working edits without publishing");
        view.WriteCurrent("a.txt", new MemoryStream(Utf8("written\n")));
        Check(File.ReadAllText(Path.Combine(work, "a.txt")) == "written\n" && view.CurrentManifest().GetEntry("a.txt")?.Length == 8 && view.Head == seed && store.Head("main") == seed && !Directory.EnumerateFiles(work, ".write-*").Any(), "live WriteCurrent atomically updates one working file without publishing");
        string readOnly = Path.Combine(work, "b.txt");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        Check(Capture(() => view.WriteCurrent("b.txt", new MemoryStream(Utf8("x")))) is IOException && File.ReadAllText(readOnly) == "keep\n", "live WriteCurrent refuses a read-only working file");
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) & ~FileAttributes.ReadOnly);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var published = view.PublishAndRelease();
        Check(published.Published && published.Head == store.Head("main") && view.Head == published.Head && view.ExecutionRoot == null && !Directory.Exists(work) && view.CurrentManifest().GetEntry("a.txt")?.Length == 8 && Text(view.OpenCurrentRead("a.txt")) == "written\n", "PublishAndRelease publishes, destroys the workspace and returns to logical mode");
        string conflictRoot = Path.Combine(root, "conflict");
        view.GetExecutionRoot(conflictRoot);
        File.WriteAllText(Path.Combine(conflictRoot, "a.txt"), "local-kept\n");
        using var rival = store.BeginChanges("main", published.Head);
        rival.Write("b.txt", Utf8("rival\n"));
        Check(rival.Commit().Published, "a rival advances the branch before release");
        var conflictHead = store.Head("main");
        var lost = view.PublishAndRelease();
        Check(!lost.Published && lost.Head == conflictHead && view.ExecutionRoot == conflictRoot && view.Head == published.Head && File.ReadAllText(Path.Combine(conflictRoot, "a.txt")) == "local-kept\n" && File.ReadAllText(Path.Combine(conflictRoot, "b.txt")) == "keep\n", "a conflicted PublishAndRelease keeps the live workspace and its local files");
        view.DiscardExecution();
        Check(view.ExecutionRoot == null && !Directory.Exists(conflictRoot) && view.Refresh() == conflictHead && Text(view.OpenCurrentRead("b.txt")) == "rival\n" && Text(view.OpenCurrentRead("a.txt")) == "written\n", "discarding the conflicted workspace and refreshing observes the rival head");
    }

    private static (SnapshotStore Store, GenerationId Seed) Setup(string root, params (string Path, string Text)[] files)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        foreach (var (path, text) in files) File.WriteAllText(Path.Combine(source, path), text);
        var store = SnapshotStore.Open(Path.Combine(root, "store"));
        return (store, store.Initialize("main", source));
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
    private static string Text(Stream stream) { using var reader = new StreamReader(stream); return reader.ReadToEnd(); }
    private static Exception? Capture(Action action) { try { action(); return null; } catch (Exception error) { return error; } }
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("WorkspaceAccessChecks: " + label);
        Console.WriteLine("PASS workspace access: " + label);
    }
    private static void Rejects<T>(SnapshotStore store, GenerationId head, string label, Action<ChangeSet> queue) where T : Exception
    {
        using var batch = store.BeginChanges("main", head);
        batch.Write("prefix.txt", Utf8("prefix"));
        var error = Capture(() => { queue(batch); batch.Commit(); });
        Check(error is T && store.Head("main") == head && store.Manifest(head).GetEntry("prefix.txt") == null, label);
    }
}
