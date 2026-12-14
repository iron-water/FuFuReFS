using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.FollowUp;

/// <summary>CSV rows: command,phase,item,ok,ms,count,detail. Info rows are not checks.</summary>
internal sealed class Report
{
    private readonly object gate = new();
    private int checks;
    private int failures;

    public Report() => Console.WriteLine("command,phase,item,ok,ms,count,detail");

    public void Check(string command, string item, bool ok, string detail = "")
    {
        lock (gate) { checks++; if (!ok) failures++; }
        Row(command, "check", item, ok, "", "", detail);
    }

    public void Measure(string command, string phase, string item, double milliseconds, bool ok, long? count = null, string detail = "")
    {
        lock (gate) { checks++; if (!ok) failures++; }
        Row(command, phase, item, ok, milliseconds.ToString("F3", CultureInfo.InvariantCulture),
            count?.ToString(CultureInfo.InvariantCulture) ?? "", detail);
    }

    public void Count(string command, string item, bool ok, long count, string detail = "")
    {
        lock (gate) { checks++; if (!ok) failures++; }
        Row(command, "count", item, ok, "", count.ToString(CultureInfo.InvariantCulture), detail);
    }

    public void Time(string command, string phase, string item, double milliseconds, long? count = null, string detail = "")
        => Row(command, phase, item, null, milliseconds.ToString("F3", CultureInfo.InvariantCulture),
            count?.ToString(CultureInfo.InvariantCulture) ?? "", detail);

    public void Info(string command, string item, string detail) => Row(command, "info", item, null, "", "", detail);

    public int Summarize()
    {
        int failed;
        int total;
        lock (gate)
        {
            failed = failures;
            total = checks;
        }
        Console.Error.WriteLine(failed == 0
            ? "followup: all " + total.ToString(CultureInfo.InvariantCulture) + " checks passed"
            : "followup: " + failed.ToString(CultureInfo.InvariantCulture) + " of " +
              total.ToString(CultureInfo.InvariantCulture) + " checks failed");
        return failed == 0 ? 0 : 1;
    }

    private void Row(string command, string phase, string item, bool? ok, string ms, string count, string detail)
    {
        string row = string.Join(',', Escape(command), phase, Escape(item),
            ok switch { true => "true", false => "false", _ => "" }, ms, count, Escape(detail));
        lock (gate) Console.WriteLine(row);
    }

    private static string Escape(string value)
    {
        string text = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return text.IndexOfAny([',', '"']) < 0 ? text : "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}

internal static class Timed
{
    public static (double Ms, T Result) Measure<T>(Func<T> action)
    {
        long start = Stopwatch.GetTimestamp();
        T result = action();
        return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, result);
    }
}

internal sealed class Options
{
    private readonly Dictionary<string, string?> values = new(StringComparer.Ordinal);

    public static Options Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length == 2)
                throw new ArgumentException("Unexpected argument: " + token + " (options start with --)");
            string key = token[2..];
            string? value = null;
            int equals = key.IndexOf('=', StringComparison.Ordinal);
            if (equals >= 0)
            {
                value = key[(equals + 1)..];
                key = key[..equals];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            if (key.Length == 0) throw new ArgumentException("Empty option name.");
            if (!options.values.TryAdd(key, value)) throw new ArgumentException("Duplicate option: --" + key);
        }
        return options;
    }

    public bool Flag(string name) =>
        values.TryGetValue(name, out string? value) &&
        (value is null || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    public int Range(string name, int fallback, int minimum, int maximum)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgumentException("--" + name + " expects an integer");
        if (result < minimum || result > maximum)
            throw new ArgumentOutOfRangeException("--" + name, result,
                "must be between " + minimum.ToString(CultureInfo.InvariantCulture) + " and " +
                maximum.ToString(CultureInfo.InvariantCulture));
        return result;
    }

    public string[] List(string name, params string[] fallback)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null) throw new ArgumentException("--" + name + " expects a comma separated list");
        string[] list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (list.Length == 0) throw new ArgumentException("--" + name + " is empty");
        return list;
    }

    public void Allow(params string[] names)
    {
        foreach (string key in values.Keys)
            if (!names.Contains(key, StringComparer.Ordinal))
                throw new ArgumentException("Unknown option for this command: --" + key);
    }
}

/// <summary>Owns one isolated directory below the caller-provided parent. Never reuses an existing tree.</summary>
internal sealed class Sandbox : IDisposable
{
    private Sandbox(string root) => Root = root;

    public string Root { get; }

    /// <summary>Retain the tree after completion for inspection.</summary>
    public bool Keep { get; set; }

    /// <summary>Set only when the scenario ran to the end; an escaped exception keeps the tree.</summary>
    public bool Complete { get; set; }

    public static Sandbox Create(string parent, string command, bool keep)
    {
        string full = Path.GetFullPath(parent);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Parent directory not found: " + full);
        string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? volume = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || string.Equals(trimmed, volume, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Refusing to use a drive root as parent: " + full);
        if (Directory.Exists(Path.Combine(full, ".git")) || File.Exists(Path.Combine(full, "FuFuReFS.sln")))
            throw new ArgumentException("Refusing to use a repository root as parent: " + full);
        string root = Path.Combine(full, "ff-followup-" + command + "-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        return new Sandbox(root) { Keep = keep };
    }

    public string PathOf(string name) => Path.Combine(Root, name);

    public string CreatedDirectory(string name)
    {
        string path = PathOf(name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (Keep || !Complete)
        {
            Console.Error.WriteLine("followup: kept isolated root " + Root);
            return;
        }
        try
        {
            DeleteTree(Root);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("followup: cleanup failed (" + exception.GetType().Name + ": " +
                exception.Message + "); inspect " + Root);
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && attempt < 10)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }
}

internal readonly record struct SeedReport(string Digest, int Files, int RenameFiles);

/// <summary>Deterministic tiny files. Content is fNNNNNN:vVERSION:payload, so checksums do not depend on metadata.</summary>
internal static class Data
{
    public static readonly DateTime Stamp = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public const int RenameFiles = 100;

    public static readonly string[] ContentMergePaths =
    [
        Path.Combine("auto", "merge-a.txt"),
        Path.Combine("auto", "merge-b.txt"),
    ];

    public static readonly string[] ConflictPaths =
    [
        Path.Combine("manual", "conflict-modify.txt"),
        Path.Combine("manual", "conflict-delete.txt"),
    ];

    public static readonly (string Relative, string Text)[] MergeSeedFiles =
    [
        (Path.Combine("auto", "merge-a.txt"), "base-auto-a"),
        (Path.Combine("auto", "merge-b.txt"), "base-auto-b"),
        (Path.Combine("manual", "conflict-modify.txt"), "base-conflict-modify"),
        (Path.Combine("manual", "conflict-delete.txt"), "base-conflict-delete"),
        (Path.Combine("same", "same.txt"), "base-same"),
        ("ours-only.txt", "base-ours-only"),
        ("theirs-only.txt", "base-theirs-only"),
    ];

    public static string Relative(int index) => Path.Combine(
        "d" + (index / 10).ToString("D3", CultureInfo.InvariantCulture),
        FileName(index));

    public static string FileName(int index) => "f" + index.ToString("D6", CultureInfo.InvariantCulture) + ".txt";

    public static string Content(int index, int version) =>
        "f" + index.ToString("D6", CultureInfo.InvariantCulture) +
        ":v" + version.ToString(CultureInfo.InvariantCulture) +
        ":" + new string((char)('a' + index % 26), 48);

    public static string RenameRelative(int index) => Path.Combine("rename-100", RenameName(index));

    public static string RenameName(int index) => "r" + index.ToString("D3", CultureInfo.InvariantCulture) + ".txt";

    public static string RenameContent(int index) =>
        "rename:" + index.ToString("D3", CultureInfo.InvariantCulture) +
        ":" + new string((char)('a' + index % 26), 24);

    public static SeedReport Seed(string source, int files)
    {
        Directory.CreateDirectory(source);
        var hashes = new byte[files][];
        int groups = (files + 9) / 10;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8) };
        Parallel.For(0, groups, parallel, group =>
        {
            string directory = Path.Combine(source, "d" + group.ToString("D3", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(directory);
            int end = Math.Min(files, (group + 1) * 10);
            for (int index = group * 10; index < end; index++)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(Content(index, 0));
                string path = Path.Combine(directory, FileName(index));
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, Stamp);
                hashes[index] = SHA256.HashData(bytes);
            }
        });

        string renameDirectory = Path.Combine(source, "rename-100");
        Directory.CreateDirectory(renameDirectory);
        var renameHashes = new byte[RenameFiles][];
        for (int index = 0; index < RenameFiles; index++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(RenameContent(index));
            string path = Path.Combine(renameDirectory, RenameName(index));
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, Stamp);
            renameHashes[index] = SHA256.HashData(bytes);
        }

        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int index = 0; index < files; index++)
        {
            Append(digest, Relative(index));
            digest.AppendData(hashes[index]);
        }
        for (int index = 0; index < RenameFiles; index++)
        {
            Append(digest, RenameRelative(index));
            digest.AppendData(renameHashes[index]);
        }
        return new(Convert.ToHexString(digest.GetHashAndReset()), files, RenameFiles);
    }

    public static void SeedMerge(string source)
    {
        Directory.CreateDirectory(source);
        foreach (var (relative, text) in MergeSeedFiles) WriteText(source, relative, text);
    }

    public static void Write(string root, int index, int version)
    {
        string relative = Relative(index);
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Content(index, version));
    }

    public static void WriteText(string root, string relative, string text)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, Stamp);
    }

    public static void Delete(string root, string relative) => File.Delete(Path.Combine(root, relative));

    public static string Text(string relative, string suffix)
    {
        string name = Path.GetFileName(relative);
        return suffix + "-" + name;
    }

    private static void Append(IncrementalHash hash, string relative)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(relative.Replace('\\', '/')));
        hash.AppendData([0]);
    }
}

internal static class Verify
{
    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return HashStream(stream);
    }

    public static string HashStream(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>Hashes the named files on disk and compares them with the manifest; use <see cref="GenerationFile"/> for stored bytes.</summary>
    public static string Files(SnapshotStore store, GenerationId id, string root, IReadOnlyDictionary<string, string> expected)
    {
        var manifest = store.Manifest(id);
        var failures = new List<string>();
        foreach (var (relative, text) in expected.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string expectedHash = HashText(text);
            var entry = manifest.GetEntry(relative);
            if (entry is not { Kind: EntryKind.File, Sha256: { } recorded })
            {
                failures.Add(relative + "=missing-manifest");
                continue;
            }
            if (!Same(recorded, expectedHash)) failures.Add(relative + "=manifest");
            string disk = Path.Combine(root, entry.RelativePath);
            if (!File.Exists(disk)) failures.Add(relative + "=missing-disk");
            else if (!Same(HashFile(disk), expectedHash)) failures.Add(relative + "=disk");
            if (failures.Count >= 6) break;
        }
        return string.Join(';', failures);
    }

    public static string GenerationFile(SnapshotStore store, GenerationId id, string relative, string expectedText)
    {
        using var source = store.OpenRead(id, relative);
        return Same(HashStream(source), HashText(expectedText)) ? "" : relative + "=generation";
    }

    public static bool DirectoryEntry(SnapshotStore store, GenerationId id, string relative, out string detail)
    {
        var entry = store.Manifest(id).GetEntry(relative);
        if (entry is { Kind: EntryKind.Directory })
        {
            detail = "";
            return true;
        }
        detail = relative + "=" + (entry?.Kind.ToString() ?? "missing");
        return false;
    }

    /// <summary>Samples first/middle/last files plus optional required paths, checking disk and generation hashes.</summary>
    public static string Sample(SnapshotStore store, GenerationId id, string root, int sampleCount, TreeManifest manifest,
        params string[] required)
    {
        var files = manifest.Entries.Where(entry => entry.Kind == EntryKind.File).ToArray();
        var paths = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void Add(string path)
        {
            if (seen.Add(path)) paths.Add(path);
        }
        foreach (string path in required) Add(path);
        if (sampleCount > 0 && files.Length > 0)
        {
            Add(files[0].RelativePath);
            Add(files[files.Length / 2].RelativePath);
            Add(files[^1].RelativePath);
            for (int i = 3; i < sampleCount; i++)
                Add(files[(int)((long)i * (files.Length - 1) / Math.Max(1, sampleCount - 1))].RelativePath);
        }

        var failures = new List<string>();
        foreach (string path in paths)
        {
            var entry = manifest.GetEntry(path);
            if (entry is not { Kind: EntryKind.File, Sha256: { } expected })
            {
                failures.Add(path + "=missing-manifest");
                continue;
            }
            string disk = Path.Combine(root, entry.RelativePath);
            if (!File.Exists(disk)) failures.Add(path + "=missing-disk");
            else if (!Same(HashFile(disk), expected)) failures.Add(path + "=disk");
            using var source = store.OpenRead(id, entry.RelativePath);
            if (!Same(HashStream(source), expected)) failures.Add(path + "=generation");
            if (failures.Count >= 6) break;
        }
        return string.Join(';', failures);
    }

    /// <summary>Reads every file in the generation and on disk. Expensive on purpose; opt in with --full-verify.</summary>
    public static string Full(SnapshotStore store, GenerationId id, string root)
    {
        var manifest = store.Manifest(id);
        var failures = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        store.VisitFiles(id, (entry, source) =>
        {
            seen.Add(entry.RelativePath);
            if (failures.Count >= 6) return;
            if (entry.Sha256 is not { } expected)
            {
                failures.Add(entry.RelativePath + "=missing-hash");
                return;
            }
            string disk = Path.Combine(root, entry.RelativePath);
            if (!File.Exists(disk)) failures.Add(entry.RelativePath + "=missing-disk");
            else if (!Same(HashFile(disk), expected)) failures.Add(entry.RelativePath + "=disk");
            if (!Same(HashStream(source), expected)) failures.Add(entry.RelativePath + "=generation");
        });
        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(root, path);
            if (seen.Contains(relative)) continue;
            failures.Add(relative + "=extra");
            if (failures.Count >= 6) break;
        }
        if (manifest.FileCount != seen.Count) failures.Add("file-count=" + seen.Count + "/" + manifest.FileCount);
        return string.Join(';', failures);
    }

    public static string DirectoryDigest(string directory)
    {
        if (!Directory.Exists(directory)) return "missing";
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                     .OrderBy(value => value, StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
            digest.AppendData(Encoding.UTF8.GetBytes(relative));
            digest.AppendData([0]);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            digest.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(digest.GetHashAndReset());
    }
}

internal static class Workspaces
{
    public static string Close(Workspace workspace)
    {
        string error = "";
        try { workspace.Destroy(); }
        catch (Exception exception) { error = "destroy " + exception.GetType().Name + ": " + exception.Message; }
        try { workspace.Dispose(); }
        catch (Exception exception) { error = Append(error, "dispose " + exception.GetType().Name + ": " + exception.Message); }
        return error;
    }

    public static string Release(object instance)
    {
        try
        {
            if (instance is IDisposable disposable) disposable.Dispose();
            else if (instance is IAsyncDisposable asynchronous) asynchronous.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return "";
        }
        catch (Exception exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }

    public static string CloseLease(WarmLease lease)
    {
        string error = "";
        try { lease.Workspace.Destroy(); }
        catch (Exception exception) { error = "destroy " + exception.GetType().Name + ": " + exception.Message; }
        try { lease.Dispose(); }
        catch (Exception exception) { error = Append(error, "dispose " + exception.GetType().Name + ": " + exception.Message); }
        return error;
    }

    private static string Append(string current, string next) => current.Length == 0 ? next : current + "; " + next;
}

internal static class SupportInfo
{
    public static string Build()
    {
        var store = typeof(SnapshotStore).Assembly;
        var core = typeof(ReFS).Assembly;
        string where = store.Location;
        string built = "";
        try { built = File.GetLastWriteTimeUtc(where).ToString("O", CultureInfo.InvariantCulture); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "store=" + store.GetName().Name + "/" + store.GetName().Version +
            ";core=" + core.GetName().Name + "/" + core.GetName().Version +
            ";assembly=" + where +
            ";built=" + built +
            ";dotnet=" + Environment.Version +
            ";os=" + Environment.OSVersion.VersionString +
            ";cpus=" + Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture);
    }

    public static string Volume(VolumeCapabilities capabilities) =>
        "fs=" + (capabilities.FileSystem ?? "?") +
        ";volume=" + (capabilities.VolumeId ?? "?") +
        ";cluster=" + capabilities.ClusterBytes.ToString(CultureInfo.InvariantCulture) +
        ";blockClone=" + capabilities.SupportsBlockCloning.ToString(CultureInfo.InvariantCulture) +
        ";devDrive=" + (capabilities.IsDevDrive?.ToString(CultureInfo.InvariantCulture) ?? "?") +
        ";reason=" + (capabilities.UnavailableReason ?? "-");
}
