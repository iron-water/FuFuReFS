using System.ComponentModel;
using System.Diagnostics;
using FuFuReFS;

var refs = args switch { [] => null, ["--refs", var p] => p, ["--refs", var p, "--quota"] => p,
    _ => throw new ArgumentException("Usage: FuFuReFS.Tests [--refs <existing directory on ReFS> [--quota]]") };
var tmp = NewFixture(Path.GetTempPath());
try
{
    Portable(tmp);
    if (refs is null) Console.WriteLine("SKIP native block cloning (supply --refs on a real ReFS volume)");
    else
    {
        var caps = ReFS.Probe(refs);
        Check(caps.SupportsBlockCloning && caps.ClusterBytes != 0, "real ReFS required: " + caps.UnavailableReason);
        var real = NewFixture(refs);
        try { NativeClones(real, tmp, caps, args.Contains("--quota")); }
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
