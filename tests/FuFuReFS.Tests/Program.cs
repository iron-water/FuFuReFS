using System.ComponentModel;
using System.Diagnostics;
using FuFuReFS;

var refs = args switch { [] => null, ["--refs", var p] => p, ["--refs", var p, "--quota"] => p,
    _ => throw new ArgumentException("Usage: FuFuReFS.Tests [--refs <existing directory on ReFS> [--quota]]") };
var tmp = NewFixture(Path.GetTempPath());
try
{
    UnixCloneChecks.Run(tmp.CreateSubdirectory("unix-clone"));
    FidelityChecks.Run(tmp.CreateSubdirectory("fidelity"));
    RefsAdvancedChecks.RunPortable(tmp.CreateSubdirectory("refs-advanced"));
    Portable(tmp);
    FeatureChecks.Basics(tmp.CreateSubdirectory("features"));
    FeatureChecks.Manifest(tmp.CreateSubdirectory("manifest"));
    FeatureChecks.Tracked(tmp.CreateSubdirectory("mirror"), false);
    FeatureChecks.Storage(tmp.CreateSubdirectory("storage"));
    FeatureChecks.Scale(tmp.CreateSubdirectory("scale"), false);
    if (refs is null) Console.WriteLine("SKIP native block cloning (supply --refs on a real ReFS volume)");
    else
    {
        var caps = ReFS.Probe(refs);
        Check(caps.SupportsBlockCloning && caps.ClusterBytes != 0, "real ReFS required: " + caps.UnavailableReason);
        var real = NewFixture(refs);
        try
        {
            FidelityChecks.Run(real.CreateSubdirectory("fidelity"));
            NativeClones(real, tmp, caps, args.Contains("--quota"));
            RefsAdvancedChecks.RunNative(real.CreateSubdirectory("refs-advanced"), tmp, caps);
            FeatureChecks.Tracked(real.CreateSubdirectory("mirror"), true);
            FeatureChecks.Storage(real.CreateSubdirectory("storage"));
            FeatureChecks.Scale(real.CreateSubdirectory("scale"), true);
        }
        finally { Clean(real); }
    }
}
finally { Clean(tmp); }

static void Portable(DirectoryInfo fixture)
{
    var physical = new CloneOptions { Mode = CloneMode.PhysicalCopy, MaxParallelism = 2 };
    var source = fixture.CreateSubdirectory("source");
    var nested = source.CreateSubdirectory("nested [路径]");
    source.CreateSubdirectory("empty");
    fixture.CreateSubdirectory("outside");
    var file = Path.Combine(nested.FullName, "data.bin");
    var bytes = new byte[1024 * 1024 + 37]; new Random(11).NextBytes(bytes); File.WriteAllBytes(file, bytes);
    File.SetLastWriteTimeUtc(file, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    File.WriteAllBytes(Path.Combine(source.FullName, ".empty"), []);
    DirectoryLink(Path.Combine(source.FullName, "internal"), nested.FullName);
    DirectoryLink(Path.Combine(source.FullName, "external"), Path.Combine(fixture.FullName, "outside"));
    if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(source.FullName, "relative"), "nested [路径]/data.bin");

    string one = Path.Combine(fixture.FullName, "one.bin");
    var copied = ReFS.CloneFile(file, one, physical);
    Check(copied.Files == 1 && copied.CopiedBytes == bytes.Length && !copied.UsedBlockCloning, "explicit physical copy counts bytes");
    Check(File.ReadAllBytes(one).SequenceEqual(bytes) && File.GetLastWriteTimeUtc(file) == File.GetLastWriteTimeUtc(one), "bytes and file mtime preserved");
    Reject<IOException>(() => ReFS.CloneFile(file, one));
    Check(File.ReadAllBytes(one).SequenceEqual(bytes), "existing file untouched");

    string warm = Path.Combine(fixture.FullName, "warm"), moved = Path.Combine(fixture.FullName, "moved");
    var tree = ReFS.CloneDirectory(source.FullName, warm, physical);
    Check(tree.Files == 2 && tree.Directories == 3 && tree.Links == (OperatingSystem.IsWindows() ? 2 : 3) && tree.CopiedBytes == bytes.Length, "tree counts regular files, directories and links separately");
    Check(Directory.Exists(Path.Combine(warm, "empty")) && new DirectoryInfo(Path.Combine(warm, "internal")).ResolveLinkTarget(true)!.FullName == Path.Combine(warm, nested.Name), "empty directory and internal absolute link");
    Directory.Move(warm, moved); ReFS.RebaseLinksAfterMove(moved, warm);
    Check(new DirectoryInfo(Path.Combine(moved, "external")).ResolveLinkTarget(true)!.FullName == Path.Combine(fixture.FullName, "outside"), "external link survives relocation");
    File.WriteAllText(Path.Combine(moved, "internal", "data.bin"), "independent");
    Check(File.ReadAllText(Path.Combine(moved, nested.Name, "data.bin")) == "independent" && File.ReadAllBytes(file).SequenceEqual(bytes), "writing a moved tree does not modify its source");
    if (!OperatingSystem.IsWindows()) Check(new FileInfo(Path.Combine(moved, "relative")).LinkTarget == "nested [路径]/data.bin", "internal relative link stays relative");

    string stage = Path.Combine(fixture.FullName, "stage"), final = Path.Combine(fixture.FullName, "final");
    ReFS.CloneDirectory(source.FullName, stage, physical with { Links = new(source.FullName, final) });
    Directory.Move(stage, final);
    Check(File.ReadAllBytes(Path.Combine(final, "internal", "data.bin")).SequenceEqual(bytes), "link mapping uses the final path, not the staging path");
    Reject<IOException>(() => ReFS.CloneDirectory(source.FullName, moved, physical));
    Reject<IOException>(() => ReFS.CloneDirectory(source.FullName, Path.Combine(source.FullName, "overlap"), physical));
    Reject<IOException>(() => ReFS.CloneDirectory(source.FullName, Path.Combine(source.FullName, "external", "through-link"), physical));
    Reject<ArgumentOutOfRangeException>(() => ReFS.CloneDirectory(source.FullName, warm, physical with { MaxParallelism = 0 }));
    Reject<OperationCanceledException>(() => ReFS.CloneDirectory(source.FullName, warm, physical, new CancellationToken(true)));
    Check(!Directory.Exists(warm) && !Directory.Exists(Path.Combine(source.FullName, "overlap")), "invalid and cancelled requests leave no destination");
    if (!ReFS.Probe(fixture.FullName).SupportsBlockCloning)
    {
        Reject<NotSupportedException>(() => ReFS.CloneFile(file, warm, new() { Mode = CloneMode.RequireBlockClone }));
        var automatic = ReFS.CloneFile(file, warm);
        Check(!automatic.UsedBlockCloning && automatic.CopiedBytes == bytes.Length, "automatic fallback on an unsupported volume");
        File.Delete(warm);
    }
    if (OperatingSystem.IsWindows())
    {
        if (!source.FullName.StartsWith(@"\\", StringComparison.Ordinal))
            Reject<IOException>(() => ReFS.CloneDirectory(source.FullName, @"\\?\" + Path.Combine(source.FullName, "alias-overlap"), physical));
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Reject<IOException>(() => ReFS.CloneDirectory(source.FullName, warm, physical));
        Check(!Directory.Exists(warm) && Directory.Exists(nested.FullName), "failed tree copy removes its own partial output only");
    }

    // Parallel flat-directory chunk stealing (>64 files in one directory) + PreserveTimestamps=false.
    var flatSrc = fixture.CreateSubdirectory("flat-src");
    for (int i = 0; i < 200; i++) File.WriteAllBytes(Path.Combine(flatSrc.FullName, $"f{i}.bin"), new byte[i % 17 + 1]);
    string flatDst = Path.Combine(fixture.FullName, "flat-dst");
    var flatRep = ReFS.CloneDirectory(flatSrc.FullName, flatDst, physical with { PreserveTimestamps = false, MaxParallelism = 4 });
    Check(flatRep.Files == 200 && Directory.GetFiles(flatDst).Length == 200, "flat directory chunk-stealing clones all files");
    Reject<ArgumentOutOfRangeException>(() => ReFS.CloneDirectory(flatSrc.FullName, Path.Combine(fixture.FullName, "bad-buf"), physical with { CopyBufferBytes = 512 }));

    // DeleteDirectory handles read-only files and does not follow external junctions.
    var roFile = Path.Combine(flatDst, "f0.bin");
    File.SetAttributes(roFile, File.GetAttributes(roFile) | FileAttributes.ReadOnly);
    var outside = Path.Combine(fixture.FullName, "outside");
    var externalKeep = Path.Combine(outside, "keep-delete-test.txt");
    File.WriteAllText(externalKeep, "safe");
    DirectoryLink(Path.Combine(flatDst, "ext-link"), outside);
    Reject<OperationCanceledException>(() => ReFS.DeleteDirectory(flatDst, 4, new CancellationToken(true)));
    Check(File.Exists(roFile) && Directory.GetFiles(flatDst).Length == 200, "cancelled deletion leaves the tree intact");
    ReFS.DeleteDirectory(flatDst, maxParallelism: 4);
    Check(!Directory.Exists(flatDst) && File.ReadAllText(externalKeep) == "safe", "DeleteDirectory removes read-only files without following external links");

    // Collect children from two directories concurrently, then delete their files and a nested link.
    var mixed = fixture.CreateSubdirectory("delete-mixed");
    for (int i = 0; i < 6; i++)
    {
        var child = mixed.CreateSubdirectory($"parent-{i % 2}").CreateSubdirectory($"子目录-{i}");
        File.WriteAllText(Path.Combine(child.FullName, "leaf"), "delete");
        if (i == 0) DirectoryLink(Path.Combine(child.FullName, "outside"), outside);
    }
    ReFS.DeleteDirectory(mixed.FullName, maxParallelism: 4);
    Check(!Directory.Exists(mixed.FullName) && File.ReadAllText(externalKeep) == "safe", "mixed tree deletion finishes before returning and skips nested link targets");
    if (OperatingSystem.IsWindows())
    {
        Directory.CreateDirectory(mixed.FullName);
        var blocked = Path.Combine(mixed.FullName, "blocked");
        using (File.Open(blocked, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try { ReFS.DeleteDirectory(mixed.FullName, 4); throw new InvalidOperationException("Expected locked file deletion to fail"); }
            catch (IOException) { } // Cleanup callers handle I/O errors directly for small directories.
        }
        ReFS.DeleteDirectory(mixed.FullName, 4);
    }
    DirectoryLink(mixed.FullName, outside);
    ReFS.DeleteDirectory(mixed.FullName, maxParallelism: 1);
    Check(!Directory.Exists(mixed.FullName) && File.ReadAllText(externalKeep) == "safe", "deleting a root link preserves its target");

    // SyncDirectory: initial mirror, no-op re-sync, incremental update + stale deletion without touching external links.
    string syncDst = Path.Combine(fixture.FullName, "sync-dst");
    var s1 = ReFS.SyncDirectory(source.FullName, syncDst, physical);
    Check(s1.Files == 2 && s1.UnchangedFiles == 0 && s1.DeletedFiles == 0, "SyncDirectory creates missing destination");
    var s2 = ReFS.SyncDirectory(source.FullName, syncDst, physical);
    Check(s2.Files == 0 && s2.UnchangedFiles == 2 && s2.UnchangedLinks == (OperatingSystem.IsWindows() ? 2 : 3) && s2.CopiedBytes == 0, "SyncDirectory skips unchanged files and links");
    File.WriteAllText(Path.Combine(syncDst, "stale.txt"), "remove me");
    Directory.CreateDirectory(Path.Combine(syncDst, "stale-dir"));
    File.WriteAllText(Path.Combine(syncDst, "stale-dir", "old.txt"), "remove me too");
    File.WriteAllBytes(Path.Combine(syncDst, nested.Name, "data.bin"), [1, 2, 3]);
    var s3 = ReFS.SyncDirectory(source.FullName, syncDst, physical);
    Check(s3.Files == 1 && s3.UnchangedFiles == 1 && s3.DeletedFiles == 1 && s3.DeletedDirectories == 1 &&
          File.ReadAllBytes(Path.Combine(syncDst, nested.Name, "data.bin")).SequenceEqual(bytes) &&
          !File.Exists(Path.Combine(syncDst, "stale.txt")) && !Directory.Exists(Path.Combine(syncDst, "stale-dir")) &&
          File.ReadAllText(externalKeep) == "safe",
        "SyncDirectory updates changed files and removes stale entries safely");
    ReFS.DeleteDirectory(syncDst);

    var store = new ContentStore(Path.Combine(fixture.FullName, "linked-store"));
    var restored = Path.Combine(fixture.FullName, "linked-copy");
    var manifestId = store.Import(source.FullName);
    var view = store.OpenTree(manifestId);
    Reject<FileNotFoundException>(() => view.OpenRead("internal"));
    Reject<ArgumentException>(() => view.OpenRead("../data.bin"));
    store.Materialize(manifestId, restored);
    Check(ReFS.CaptureManifest(source.FullName, hashContents: true).CompareDirectory(restored).Count == 0,
        "content store round trip preserves bytes, empty directories and mapped links");
}

static void NativeClones(DirectoryInfo root, DirectoryInfo other, VolumeCapabilities caps, bool quota)
{
    var source = Path.Combine(root.FullName, "block"); var dest = Path.Combine(root.FullName, "clone");
    var bytes = new byte[checked((int)caps.ClusterBytes * 2 + 13)]; new Random(47).NextBytes(bytes); File.WriteAllBytes(source, bytes);
    var strict = new CloneOptions { Mode = CloneMode.RequireBlockClone };
    var report = ReFS.CloneFile(source, dest, strict);
    Check(report.ClonedBytes == 2L * caps.ClusterBytes && report.CopiedBytes == 13 && File.ReadAllBytes(dest).SequenceEqual(bytes), "actual duplicated extents plus bytewise tail");
    using (var writer = File.OpenWrite(dest)) writer.WriteByte((byte)~bytes[0]);
    Check(File.ReadAllBytes(source).SequenceEqual(bytes), "in-place write is copy-on-write");
    if (!StringComparer.OrdinalIgnoreCase.Equals(caps.VolumeId, ReFS.Probe(other.FullName).VolumeId))
    {
        var cross = Path.Combine(other.FullName, "cross");
        Reject<NotSupportedException>(() => ReFS.CloneFile(source, cross, strict));
        var copy = ReFS.CloneFile(source, cross);
        Check(!copy.UsedBlockCloning && copy.CopiedBytes == bytes.Length && File.ReadAllBytes(cross).SequenceEqual(bytes), "cross-volume fallback is a real copy");
    }
    // Native ReFS SyncDirectory: unchanged skipped, changed file block-cloned!
    var syncSrc = root.CreateSubdirectory("sync-src");
    var keepFile = Path.Combine(syncSrc.FullName, "keep.bin");
    var modFile = Path.Combine(syncSrc.FullName, "mod.bin");
    File.WriteAllBytes(keepFile, bytes); File.WriteAllBytes(modFile, bytes);
    var syncDst = Path.Combine(root.FullName, "sync-dst");
    var r1 = ReFS.SyncDirectory(syncSrc.FullName, syncDst, strict);
    Check(r1.Files == 2 && r1.UsedBlockCloning && r1.ClonedBytes == 4L * caps.ClusterBytes, "native ReFS SyncDirectory initial clone uses block cloning");
    File.WriteAllBytes(Path.Combine(syncDst, "mod.bin"), new byte[10]); // Corrupt size -> must re-clone mod.bin only
    var r2 = ReFS.SyncDirectory(syncSrc.FullName, syncDst, strict);
    Check(r2.Files == 1 && r2.UnchangedFiles == 1 && r2.ClonedBytes == 2L * caps.ClusterBytes && File.ReadAllBytes(Path.Combine(syncDst, "mod.bin")).SequenceEqual(bytes),
        "native ReFS SyncDirectory skips unchanged file and block-clones changed file");
    ReFS.DeleteDirectory(syncDst);
    ReFS.DeleteDirectory(syncSrc.FullName);
    if (quota)
    {
        long limits = 0;
        for (var i = 0; i < 10_000; i++)
        {
            string f = Path.Combine(root.FullName, i.ToString()); var r = ReFS.CloneFile(source, f);
            limits += r.ReferenceLimitFallbacks;
            if (r.ReferenceLimitFallbacks != 0 && (r.ClonedBytes != 0 || !File.ReadAllBytes(f).SequenceEqual(bytes))) throw new InvalidOperationException("Incomplete quota fallback");
        }
        Console.WriteLine($"PASS 10,000 retained copies; {limits} reference-limit fallbacks");
        if (limits != 0)
        {
            var denied = Path.Combine(root.FullName, "strict-at-limit");
            try { ReFS.CloneFile(source, denied, strict); throw new InvalidOperationException("Expected error 347"); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 347) { Check(!File.Exists(denied), "strict mode reports reference exhaustion and removes partial output"); }
        }
    }
}

static void Check(bool result, string label) { if (!result) throw new InvalidOperationException(label); Console.WriteLine("PASS " + label); }
static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    catch (AggregateException e) when (e.Flatten().InnerExceptions.All(ex => ex is T)) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
static DirectoryInfo NewFixture(string parent)
{
    if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
    return Directory.CreateDirectory(Path.Combine(parent, "fufurefs-test-" + Guid.NewGuid().ToString("N")));
}
static void DirectoryLink(string link, string target)
{
    if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
    var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { UseShellExecute = false, CreateNoWindow = true, Arguments = "/d /v:off /c mklink /J \"%TEST_LINK%\" \"%TEST_TARGET%\"" };
    psi.Environment["TEST_LINK"] = link; psi.Environment["TEST_TARGET"] = target;
    using var p = Process.Start(psi)!; p.WaitForExit(); if (p.ExitCode != 0) throw new IOException("Could not create junction fixture");
}
static void Clean(DirectoryInfo dir)
{
    if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
        foreach (var entry in dir.EnumerateFileSystemInfos()) { if (entry is DirectoryInfo child) Clean(child); else entry.Delete(); }
    dir.Delete();
}
