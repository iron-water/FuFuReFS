using System.Globalization;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.FollowUp;

/// <summary>Times three checkpoints: mkdir, one-file edit, and renaming a directory with 100 files.</summary>
internal static class CheckpointScenarios
{
    private static readonly string[] KnownChecks = ["mkdir", "modify", "rename"];

    public static void Run(string parent, Options options, Report report)
    {
        const string command = "checkpoints";
        options.Allow("files", "checks", "full-verify", "keep");
        int files = options.Range("files", 200, 1, 1_000_000);
        string[] checks = options.List("checks", KnownChecks);
        foreach (string check in checks)
            if (!KnownChecks.Contains(check, StringComparer.Ordinal))
                throw new ArgumentException("--checks expects a comma separated subset of mkdir,modify,rename; got: " + check);
        if (checks.Distinct(StringComparer.Ordinal).Count() != checks.Length)
            throw new ArgumentException("--checks contains duplicates.");
        bool fullVerify = options.Flag("full-verify");

        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        var seed = Data.Seed(source, files);
        report.Info(command, "build", SupportInfo.Build());
        report.Info(command, "volume", SupportInfo.Volume(ReFS.Probe(sandbox.Root)));
        report.Info(command, "seed", "files=" + files.ToString(CultureInfo.InvariantCulture) +
            ";renameFiles=" + seed.RenameFiles.ToString(CultureInfo.InvariantCulture) +
            ";sha256=" + seed.Digest + ";fullVerify=" + fullVerify.ToString(CultureInfo.InvariantCulture));

        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        try
        {
            var initial = store.Initialize("main", source);
            report.Check(command, "initialize", initial.ToString().Length > 0, initial.ToString());
            string seedVerify = Verify.Sample(store, initial, source, 3, store.Manifest(initial),
                Data.Relative(0), Data.Relative(files - 1),
                Data.RenameRelative(0), Data.RenameRelative(Data.RenameFiles - 1));
            report.Check(command, "seed", seedVerify.Length == 0,
                seedVerify.Length == 0 ? "sha256=" + seed.Digest : seedVerify);
            var workspace = store.Fork("main", sandbox.PathOf("workspace"));
            try
            {
                // Pay the first full index cost before timing any delta.
                var baseline = workspace.Checkpoint();
                report.Info(command, "baseline", "generation=" + baseline.Id +
                    ";changed=" + baseline.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                    ";incremental=" + baseline.Incremental.ToString(CultureInfo.InvariantCulture) +
                    ";journalRecords=" + baseline.JournalRecords.ToString(CultureInfo.InvariantCulture) +
                    ";fallback=" + (baseline.FallbackReason ?? "-"));

                var previous = baseline.Id;
                int version = 1;
                foreach (string check in checks)
                {
                    switch (check)
                    {
                        case "mkdir": MeasureMkdir(); break;
                        case "modify": MeasureModify(); break;
                        case "rename": MeasureRename(); break;
                    }
                }

                void MeasureMkdir()
                {
                    string relative = "scenario-mkdir";
                    Directory.CreateDirectory(Path.Combine(workspace.Root, relative));
                    var (milliseconds, checkpoint) = Timed.Measure(() => workspace.Checkpoint());
                    var failures = new List<string>();
                    if (checkpoint.Id == previous) failures.Add("generation-unchanged");
                    if (checkpoint.ChangedPaths < 1)
                        failures.Add("changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture));
                    if (!Verify.DirectoryEntry(store, checkpoint.Id, relative, out string detail)) failures.Add(detail);
                    if (fullVerify) Add(failures, "full", Verify.Full(store, checkpoint.Id, workspace.Root));
                    report.Measure(command, "checkpoint", "mkdir", milliseconds, failures.Count == 0,
                        checkpoint.ChangedPaths, Detail(checkpoint, failures));
                    previous = checkpoint.Id;
                }

                void MeasureModify()
                {
                    version++;
                    Data.Write(workspace.Root, 0, version);
                    string relative = Data.Relative(0);
                    string expected = Data.Content(0, version);
                    var (milliseconds, checkpoint) = Timed.Measure(() => workspace.Checkpoint());
                    var failures = new List<string>();
                    if (checkpoint.Id == previous) failures.Add("generation-unchanged");
                    if (checkpoint.ChangedPaths < 1)
                        failures.Add("changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture));
                    Add(failures, "file", Verify.Files(store, checkpoint.Id, workspace.Root,
                        new Dictionary<string, string> { [relative] = expected }));
                    Add(failures, "stored", Verify.GenerationFile(store, checkpoint.Id, relative, expected));
                    if (fullVerify) Add(failures, "full", Verify.Full(store, checkpoint.Id, workspace.Root));
                    report.Measure(command, "checkpoint", "modify", milliseconds, failures.Count == 0,
                        checkpoint.ChangedPaths, Detail(checkpoint, failures));
                    previous = checkpoint.Id;
                }

                void MeasureRename()
                {
                    string oldRelative = "rename-100";
                    string newRelative = "renamed-100";
                    string oldPath = Path.Combine(workspace.Root, oldRelative);
                    string newPath = Path.Combine(workspace.Root, newRelative);
                    string before = Verify.DirectoryDigest(oldPath);
                    Directory.Move(oldPath, newPath);
                    string after = Verify.DirectoryDigest(newPath);
                    var (milliseconds, checkpoint) = Timed.Measure(() => workspace.Checkpoint());
                    var failures = new List<string>();
                    if (checkpoint.Id == previous) failures.Add("generation-unchanged");
                    if (checkpoint.ChangedPaths < 1)
                        failures.Add("changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture));
                    if (before == "missing" || after == "missing" || !Verify.Same(before, after))
                        failures.Add("directory-digest");
                    if (Directory.Exists(oldPath)) failures.Add("old-directory-present");
                    if (!Directory.Exists(newPath)) failures.Add("new-directory-missing");
                    if (!Verify.DirectoryEntry(store, checkpoint.Id, newRelative, out string detail)) failures.Add(detail);
                    var expected = new Dictionary<string, string>();
                    for (int index = 0; index < Data.RenameFiles; index++)
                        expected[Path.Combine(newRelative, Data.RenameName(index))] = Data.RenameContent(index);
                    Add(failures, "files", Verify.Files(store, checkpoint.Id, workspace.Root, expected));
                    foreach (int index in new[] { 0, Data.RenameFiles / 2, Data.RenameFiles - 1 })
                        Add(failures, "stored", Verify.GenerationFile(store, checkpoint.Id,
                            Path.Combine(newRelative, Data.RenameName(index)), Data.RenameContent(index)));
                    if (fullVerify) Add(failures, "full", Verify.Full(store, checkpoint.Id, workspace.Root));
                    report.Measure(command, "checkpoint", "rename", milliseconds, failures.Count == 0,
                        checkpoint.ChangedPaths, Detail(checkpoint, failures));
                    previous = checkpoint.Id;
                }
            }
            finally
            {
                string cleanup = Workspaces.Close(workspace);
                if (cleanup.Length > 0) report.Check(command, "workspace-cleanup", false, cleanup);
            }
        }
        finally
        {
            string release = Workspaces.Release(store);
            if (release.Length > 0) report.Check(command, "store-release", false, release);
        }
        sandbox.Complete = true;
    }

    private static string Detail(Checkpoint checkpoint, List<string> failures) =>
        "incremental=" + checkpoint.Incremental.ToString(CultureInfo.InvariantCulture) +
        ";journalRecords=" + checkpoint.JournalRecords.ToString(CultureInfo.InvariantCulture) +
#if STREAM_MERGE
        ";hashed=" + checkpoint.HashedFiles + ";reused=" + checkpoint.ReusedHashes + ";scannedDirs=" + checkpoint.ScannedDirectories +
#endif
        ";fallback=" + (checkpoint.FallbackReason ?? "-") +
        ";generation=" + checkpoint.Id +
        ";verify=" + (failures.Count == 0 ? "ok" : string.Join(';', failures));

    private static void Add(List<string> failures, string prefix, string detail)
    {
        if (detail.Length > 0) failures.Add(prefix + "=" + detail);
    }
}
