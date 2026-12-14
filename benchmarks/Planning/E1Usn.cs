using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using FuFuReFS;

// E1: run 20 namespace/data operations and report the USN reason bits observed for the affected
// file ID, then time one independent read of many existing journal records. Read-only with respect
// to journal and volume configuration: no journal creation, resize, deletion or forced wrap.
internal static class E1Usn
{
    private static readonly (uint Bit, string Name)[] ReasonNames =
    [
        (0x00000001, "DATA_OVERWRITE"),
        (0x00000002, "DATA_EXTEND"),
        (0x00000004, "DATA_TRUNCATION"),
        (0x00000010, "NAMED_DATA_OVERWRITE"),
        (0x00000020, "NAMED_DATA_EXTEND"),
        (0x00000040, "NAMED_DATA_TRUNCATION"),
        (0x00000100, "FILE_CREATE"),
        (0x00000200, "FILE_DELETE"),
        (0x00000400, "EA_CHANGE"),
        (0x00000800, "SECURITY_CHANGE"),
        (0x00001000, "RENAME_OLD_NAME"),
        (0x00002000, "RENAME_NEW_NAME"),
        (0x00004000, "INDEXABLE_CHANGE"),
        (0x00008000, "BASIC_INFO_CHANGE"),
        (0x00010000, "HARD_LINK_CHANGE"),
        (0x00020000, "COMPRESSION_CHANGE"),
        (0x00040000, "ENCRYPTION_CHANGE"),
        (0x00080000, "OBJECT_ID_CHANGE"),
        (0x00100000, "REPARSE_POINT_CHANGE"),
        (0x00200000, "STREAM_CHANGE"),
        (0x00400000, "TRANSACTED_CHANGE"),
        (0x00800000, "INTEGRITY_CHANGE"),
        (0x80000000, "CLOSE"),
    ];

    public static int Run(Args args)
    {
        args.EnsureOnly("parent", "read-target", "file-bytes", "keep", "wait");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("E1 requires Windows and a ReFS volume.");
        string parent = args.Required("parent");
        int readTarget = args.Int("read-target", 100_000);
        int fileBytes = args.Int("file-bytes", 4096);
        if (readTarget is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(readTarget), "--read-target must be between 0 and 1000000.");
        if (fileBytes is < 8 or > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(fileBytes), "--file-bytes must be between 8 and 1048576.");
        bool keep = args.Flag("keep");

        using var root = new PlanRoot(parent, "e1", keep);
        var capabilities = ReFS.Probe(root.FullPath);
        if (capabilities.FileSystem != "ReFS" || capabilities.VolumeId == null)
            throw new NotSupportedException("E1 requires a ReFS volume: " + (capabilities.UnavailableReason ?? capabilities.FileSystem));
        bool elevated = Security.IsElevated();
        Console.Error.WriteLine($"E1: filesystem={capabilities.FileSystem} cluster={capabilities.ClusterBytes} " +
            $"user={Environment.UserName} elevated={elevated}");
        if (elevated)
            Console.Error.WriteLine("WARNING: this process uses an elevated token. The unprivileged-read requirement is not covered by this run.");

        string tree = root.Sub("tree");
        Directory.CreateDirectory(Path.Combine(tree, "temp"));
        Directory.CreateDirectory(Path.Combine(tree, "moved"));
        byte[] payload = new byte[fileBytes];
        new Random(42).NextBytes(payload);
        DateTime stamp = new(2025, 1, 1, 5, 0, 0, DateTimeKind.Utc);

        string P(string relative) => Path.Combine(tree, relative);
        void Prepare(string relative, byte[] data)
        {
            string path = P(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, data);
            File.SetLastWriteTimeUtc(path, stamp);
        }
        Guid[] Lookup(params string[] relativePaths)
        {
            if (relativePaths.Length == 0) return [];
            var manifest = ReFS.CaptureManifest(tree);
            var ids = new List<Guid>(relativePaths.Length);
            foreach (string relative in relativePaths)
                if (manifest.GetEntry(relative)?.FileId is Guid id) ids.Add(id);
            return ids.ToArray();
        }

        Csv.Header("seq", "operation", "watchedPaths", "volumeRecords", "matchedRecords",
            "reasons", "reasonNames", "attributes", "error", "ms", "recordOrder");
        int seq = 0;

        void Step(string operation, Action action, string[] watch, Action? setup = null)
        {
            try
            {
                setup?.Invoke();
            }
            catch (Exception e)
            {
                Csv.Write(++seq, operation, watch.Length, "", "", "", "", "", e.GetType().Name + ": " + e.Message, "", "");
                Console.Error.WriteLine($"{operation}: setup failed: {e.Message}");
                return;
            }
            Guid[] before = Lookup(watch);
            var stepCursor = ReFS.GetUsnCursor(tree);
            BenchTime timing = default;
            string? error = null;
            try
            {
                timing = Bench.Time(action);
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
            }
            Guid[] after = Lookup(watch);
            var wanted = before.Concat(after).ToHashSet();
            var batch = ReFS.ReadUsnChanges(tree, stepCursor);
            var matched = batch.Records.Where(record => wanted.Contains(record.FileId)).ToList();
            uint reasons = 0;
            FileAttributes? attributes = null;
            foreach (var record in matched)
            {
                reasons |= record.Reason;
                attributes = (attributes ?? 0) | record.Attributes;
            }
            Csv.Write(++seq, operation, watch.Length, batch.Records.Count, matched.Count,
                reasons == 0 ? "" : "0x" + reasons.ToString("x8", CultureInfo.InvariantCulture),
                Decode(reasons), attributes?.ToString() ?? "", error ?? "", timing.Ms,
                string.Join(" > ", matched.Select(r => Decode(r.Reason))));
            if (error != null) Console.Error.WriteLine($"{operation}: {error}");
        }

        // 1-15: regular file operations.
        Step("create-empty-file", () => File.WriteAllBytes(P("temp/created-empty.bin"), []), ["temp/created-empty.bin"]);
        Step("write-new-file", () => File.WriteAllBytes(P("temp/written.bin"), payload), ["temp/written.bin"]);
        Step("overwrite-same-length", () =>
        {
            byte[] changed = [.. payload];
            changed[0] ^= 0xff;
            File.WriteAllBytes(P("temp/overwrite.bin"), changed);
        }, ["temp/overwrite.bin"], () => Prepare("temp/overwrite.bin", payload));
        Step("append-data", () =>
        {
            using var stream = new FileStream(P("temp/append.bin"), FileMode.Append, FileAccess.Write);
            stream.Write(payload, 0, Math.Min(16, payload.Length));
        }, ["temp/append.bin"], () => Prepare("temp/append.bin", payload));
        Step("truncate-data", () =>
        {
            using var stream = new FileStream(P("temp/truncate.bin"), FileMode.Open, FileAccess.Write);
            stream.SetLength(16);
        }, ["temp/truncate.bin"], () => Prepare("temp/truncate.bin", payload));
        Step("set-last-write-time", () => File.SetLastWriteTimeUtc(P("temp/stamp.bin"), stamp.AddHours(1)),
            ["temp/stamp.bin"], () => Prepare("temp/stamp.bin", payload));
        Step("set-readonly-attributes", () =>
        {
            string path = P("temp/attrs.bin");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }, ["temp/attrs.bin"], () => Prepare("temp/attrs.bin", payload));
        Step("rename-file", () => File.Move(P("temp/rename-a.bin"), P("temp/rename-b.bin")),
            ["temp/rename-a.bin", "temp/rename-b.bin"], () => Prepare("temp/rename-a.bin", payload));
        Step("move-file-to-directory", () => File.Move(P("temp/move-a.bin"), P("moved/move-b.bin")),
            ["temp/move-a.bin", "moved/move-b.bin"], () => Prepare("temp/move-a.bin", payload));
        Step("copy-file", () => File.Copy(P("temp/copy-source.bin"), P("temp/copy-target.bin")),
            ["temp/copy-source.bin", "temp/copy-target.bin"], () => Prepare("temp/copy-source.bin", payload));
        Step("delete-file", () => File.Delete(P("temp/delete-me.bin")),
            ["temp/delete-me.bin"], () => Prepare("temp/delete-me.bin", payload));
        Step("replace-name-with-new-file", () =>
        {
            File.Delete(P("temp/reuse.bin"));
            File.WriteAllBytes(P("temp/reuse.bin"), payload);
        }, ["temp/reuse.bin"], () => Prepare("temp/reuse.bin", payload));
        Step("create-hardlink", () => CreateHardLink(P("temp/hardlink-target.bin"), P("temp/hardlink-source.bin")),
            ["temp/hardlink-source.bin", "temp/hardlink-target.bin"], () => Prepare("temp/hardlink-source.bin", payload));
        Step("write-alternate-stream", () => File.WriteAllText(P("temp/stream.bin") + ":alt", "alternate"),
            ["temp/stream.bin"], () => Prepare("temp/stream.bin", payload));
        Step("delete-pending", () =>
        {
            using var stream = new FileStream(P("temp/pending.bin"), FileMode.Open, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
            stream.WriteByte(0);
        }, ["temp/pending.bin"], () => Prepare("temp/pending.bin", payload));

        // 16-20: directory operations and a case-only rename.
        Step("create-directory", () => Directory.CreateDirectory(P("temp/created-dir")), ["temp/created-dir"]);
        Step("rename-directory", () => Directory.Move(P("temp/dir-a"), P("temp/dir-b")),
            ["temp/dir-a", "temp/dir-b"], () => Directory.CreateDirectory(P("temp/dir-a")));
        Step("move-directory-to-parent", () => Directory.Move(P("temp/dir-child"), P("moved/dir-child")),
            ["temp/dir-child", "moved/dir-child"], () => Directory.CreateDirectory(P("temp/dir-child")));
        Step("delete-empty-directory", () => Directory.Delete(P("temp/delete-dir")),
            ["temp/delete-dir"], () => Directory.CreateDirectory(P("temp/delete-dir")));
        Step("case-only-rename", () => File.Move(P("temp/CaseName.txt"), P("temp/casename.txt")),
            ["temp/CaseName.txt", "temp/casename.txt"], () => Prepare("temp/CaseName.txt", payload));

        if (args.Flag("wait")) E1JournalWait.Run(tree, ref seq);

        if (readTarget > 0)
        {
            try
            {
                string bulk = root.Sub("bulk");
                var readCursor = ReFS.GetUsnCursor(tree);
                const int perDirectory = 1000;
                int made = 0;
                for (int directory = 0; made < readTarget; directory++)
                {
                    string path = Path.Combine(bulk, directory.ToString("D4", CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(path);
                    for (int i = 0; i < perDirectory && made < readTarget; i++, made++)
                        File.WriteAllBytes(Path.Combine(path, i.ToString("D6", CultureInfo.InvariantCulture)), []);
                    if ((directory + 1) % 10 == 0) Console.Error.WriteLine($"E1: created {made}/{readTarget} journal-generating files");
                }
                UsnBatch? batch = null;
                var timing = Bench.Time(() => batch = ReFS.ReadUsnChanges(tree, readCursor));
                int records = batch!.Records.Count;
                Csv.Write(++seq, "read-existing-journal", readTarget, records, records,
                    "", "", "", records >= readTarget ? "" : "fewer records than requested files", timing.Ms, "");
                Console.Error.WriteLine($"E1: read {records} volume records in {timing.Ms:F1} ms " +
                    $"({(timing.Ms > 0 ? records / timing.Ms * 1000 : 0):F0} records/s), allocations {timing.AllocatedBytes} bytes");
            }
            catch (Exception e) when (e is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
            {
                Csv.Write(++seq, "read-existing-journal", readTarget, "", "", "", "", "", e.GetType().Name + ": " + e.Message, "", "");
                Console.Error.WriteLine("E1 read failed; the cursor may have been lost if the journal wrapped: " + e.Message);
            }
        }

        root.Completed = true;
        return 0;
    }

    private static string Decode(uint reason)
    {
        if (reason == 0) return "";
        var names = new List<string>();
        uint known = 0;
        foreach (var (bit, name) in ReasonNames)
        {
            if ((reason & bit) == 0) continue;
            names.Add(name);
            known |= bit;
        }
        uint unknown = reason & ~known;
        if (unknown != 0) names.Add("0x" + unknown.ToString("x8", CultureInfo.InvariantCulture));
        return string.Join('|', names);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    private static void CreateHardLink(string linkPath, string existingPath)
    {
        if (!CreateHardLinkW(linkPath, existingPath, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
