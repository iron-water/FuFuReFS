using System.Globalization;
using FuFuReFS;
using FuFuReFS.Store;

namespace FuFuReFS.ForkMatrix;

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
        values.TryGetValue(name, out string? value) && (value is null || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    public int Int(string name, int fallback, int minimum, int maximum)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgumentException("--" + name + " expects an integer");
        if (result < minimum || result > maximum)
            throw new ArgumentOutOfRangeException("--" + name, result,
                "must be between " + minimum.ToString(CultureInfo.InvariantCulture) + " and " + maximum.ToString(CultureInfo.InvariantCulture));
        return result;
    }

    public int[] IntList(string name, int minimum, int maximum, params int[] fallback)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null) throw new ArgumentException("--" + name + " expects a comma separated list");
        var list = new List<int>();
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) || number < minimum || number > maximum)
                throw new ArgumentOutOfRangeException("--" + name, part,
                    "expects integers between " + minimum.ToString(CultureInfo.InvariantCulture) + " and " + maximum.ToString(CultureInfo.InvariantCulture));
            if (list.Contains(number)) throw new ArgumentException("--" + name + " repeats " + number.ToString(CultureInfo.InvariantCulture));
            list.Add(number);
        }
        if (list.Count == 0) throw new ArgumentException("--" + name + " is empty");
        return list.ToArray();
    }

    public string[] Shapes(string name, params string[] fallback)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null) throw new ArgumentException("--" + name + " expects a comma separated list");
        var list = new List<string>();
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Data.IsShape(part)) throw new ArgumentException("--" + name + " has unknown shape: " + part);
            if (list.Contains(part, StringComparer.Ordinal)) throw new ArgumentException("--" + name + " repeats shape: " + part);
            list.Add(part);
        }
        if (list.Count == 0) throw new ArgumentException("--" + name + " is empty");
        return list.ToArray();
    }

    public void Allow(params string[] names)
    {
        foreach (string key in values.Keys)
            if (!names.Contains(key, StringComparer.Ordinal))
                throw new ArgumentException("Unknown option: --" + key);
    }
}

/// <summary>Owns one isolated directory below the caller-provided parent. Never reuses an existing tree.</summary>
internal sealed class Sandbox : IDisposable
{
    private Sandbox(string root) => Root = root;

    public string Root { get; }

    /// <summary>Retain the tree after completion for inspection.</summary>
    public bool Keep { get; set; }

    /// <summary>Set only when the matrix ran to the end; an escaped exception keeps the tree.</summary>
    public bool Complete { get; set; }

    public static Sandbox Create(string parent, bool keep)
    {
        string full = Path.GetFullPath(parent);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Parent directory not found: " + full);
        string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? volume = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 0 || string.Equals(trimmed, volume, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Refusing to use a drive root as parent: " + full);
        if (Directory.Exists(Path.Combine(full, ".git")) || File.Exists(Path.Combine(full, "FuFuReFS.sln")))
            throw new ArgumentException("Refusing to use a repository root as parent: " + full);
        string root = Path.Combine(full, "ff-forkmatrix-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        return new Sandbox(root) { Keep = keep };
    }

    public string PathOf(string name) => Path.Combine(Root, name);

    public void Dispose()
    {
        if (Keep || !Complete)
        {
            Console.Error.WriteLine("forkmatrix: kept isolated root " + Root);
            return;
        }
        try
        {
            DeleteTree(Root);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("forkmatrix: cleanup failed (" + exception.GetType().Name + ": " + exception.Message + "); inspect " + Root);
        }
    }

    /// <summary>Removes one of our own trees, clearing read-only files first and retrying briefly.</summary>
    public static void DeleteTree(string path)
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

internal static class Data
{
    public static readonly DateTime Stamp = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static readonly string[] Shapes = ["flat", "wide", "deep"];
    public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsShape(string shape) => shape is "flat" or "wide" or "deep";

    public static string Relative(string shape, int index) => shape switch
    {
        "flat" => FileName(index),
        "wide" => Path.Combine("d" + (index / 10).ToString("D3", CultureInfo.InvariantCulture), FileName(index)),
        "deep" => Path.Combine(
            "a" + (index % 3).ToString(CultureInfo.InvariantCulture),
            "b" + ((index / 3) % 4).ToString(CultureInfo.InvariantCulture),
            "c" + ((index / 12) % 5).ToString(CultureInfo.InvariantCulture),
            FileName(index)),
        _ => throw new ArgumentException("Unknown shape: " + shape)
    };

    private static string FileName(int index) => "f" + index.ToString("D6", CultureInfo.InvariantCulture) + ".dat";

    /// <summary>Deterministic expected bytes independent of the source tree on disk.</summary>
    public static byte[] Content(string shape, int index, int version, int bytes)
    {
        var data = new byte[bytes];
        unchecked
        {
            uint state = 2166136261u;
            foreach (char c in shape) state = (state ^ c) * 16777619u;
            state = (state ^ (uint)index) * 16777619u;
            state = (state ^ (uint)version) * 16777619u;
            for (int i = 0; i < bytes; i++)
            {
                state = state * 1664525u + 1013904223u;
                data[i] = (byte)('a' + (state >> 24) % 26);
            }
        }
        // Always differs between versions, including for --bytes 1.
        data[0] = (byte)('0' + version % 10);
        return data;
    }

    public static void Seed(string source, string shape, int files, int bytes)
    {
        Directory.CreateDirectory(source);
        for (int index = 0; index < files; index++)
        {
            string full = Path.Combine(source, Relative(shape, index));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, Content(shape, index, 0, bytes));
            File.SetLastWriteTimeUtc(full, Stamp);
        }
    }

    public static HashSet<string> ExpectedDirectories(string shape, int files)
    {
        var directories = new HashSet<string>(PathComparer);
        for (int index = 0; index < files; index++)
            for (string? dir = Path.GetDirectoryName(Relative(shape, index)); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
                directories.Add(dir);
        return directories;
    }
}

internal static class Verifier
{
    private const int MaxFailures = 6;

    /// <summary>Checks every expected file, the file count and the directory set against deterministic contents.</summary>
    public static string Tree(string root, string shape, int files, int bytes, Func<int, int> expectedVersion)
    {
        var failures = new List<string>();
        for (int index = 0; index < files && failures.Count < MaxFailures; index++)
        {
            string relative = Data.Relative(shape, index);
            string full = Path.Combine(root, relative);
            try
            {
                if (!File.Exists(full))
                {
                    failures.Add("missing:" + relative);
                    continue;
                }
                byte[] actual = File.ReadAllBytes(full);
                byte[] expected = Data.Content(shape, index, expectedVersion(index), bytes);
                if (actual.Length != bytes || !actual.AsSpan().SequenceEqual(expected))
                    failures.Add("mismatch:" + relative);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add("read:" + relative + ":" + exception.GetType().Name);
            }
        }
        try
        {
            int actualFiles = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();
            if (actualFiles != files)
                failures.Add("files=" + actualFiles.ToString(CultureInfo.InvariantCulture) + ",expected=" + files.ToString(CultureInfo.InvariantCulture));
            var expectedDirectories = Data.ExpectedDirectories(shape, files);
            var actualDirectories = new HashSet<string>(
                Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Select(dir => Path.GetRelativePath(root, dir)),
                Data.PathComparer);
            if (!actualDirectories.SetEquals(expectedDirectories))
                failures.Add("dirs=" + actualDirectories.Count.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + expectedDirectories.Count.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            failures.Add("enumerate:" + exception.GetType().Name);
        }
        return string.Join(';', failures.Take(MaxFailures));
    }

    /// <summary>
    /// Checks the stored generation manifest against the expected counts, against a fresh disk manifest, and
    /// optionally reads file payload back through OpenRead for every file or a selected subset.
    /// </summary>
    public static string Generation(SnapshotStore store, GenerationId id, string root, string shape, int files, int bytes,
        Func<int, int> expectedVersion, bool all, IReadOnlyCollection<int>? subset)
    {
        var failures = new List<string>();
        try
        {
            var manifest = store.Manifest(id);
            if (manifest.FileCount != files)
                failures.Add("manifestFiles=" + manifest.FileCount.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + files.ToString(CultureInfo.InvariantCulture));
            if (manifest.LogicalBytes != (long)files * bytes)
                failures.Add("logicalBytes=" + manifest.LogicalBytes.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + ((long)files * bytes).ToString(CultureInfo.InvariantCulture));
            int expectedDirectories = Data.ExpectedDirectories(shape, files).Count;
            if (manifest.DirectoryCount != expectedDirectories)
                failures.Add("manifestDirs=" + manifest.DirectoryCount.ToString(CultureInfo.InvariantCulture) +
                    ",expected=" + expectedDirectories.ToString(CultureInfo.InvariantCulture));
            if (manifest.LinkCount != 0)
                failures.Add("links=" + manifest.LinkCount.ToString(CultureInfo.InvariantCulture));
            var disk = ReFS.CaptureManifest(root, true);
            if (manifest.RootHash != disk.RootHash) failures.Add("manifestRootHash");
        }
        catch (Exception exception)
        {
            failures.Add("manifest:" + exception.GetType().Name + ":" + exception.Message);
        }
        IEnumerable<int> indices = all ? Enumerable.Range(0, files) : subset ?? Array.Empty<int>();
        foreach (int index in indices)
        {
            if (failures.Count >= MaxFailures) break;
            string relative = Data.Relative(shape, index);
            try
            {
                using var stream = store.OpenRead(id, relative);
                if (stream.Length != bytes)
                {
                    failures.Add("storedLength:" + relative);
                    continue;
                }
                byte[] actual = new byte[bytes];
                stream.ReadExactly(actual);
                if (!actual.AsSpan().SequenceEqual(Data.Content(shape, index, expectedVersion(index), bytes)))
                    failures.Add("storedContent:" + relative);
            }
            catch (Exception exception)
            {
                failures.Add("storedRead:" + relative + ":" + exception.GetType().Name);
            }
        }
        return string.Join(';', failures.Take(MaxFailures));
    }
}

internal sealed record TrialResult(string Shape, int Concurrency, int Repeat, double ForkMs, double CheckpointMs,
    double TotalMs, double DestroyMs, int Changed, bool Verified, string Detail);

internal sealed class MatrixReport
{
    private int checks;
    private int failures;

    public MatrixReport() => Console.WriteLine("phase,shape,concurrency,repeat,files,bytes,fork_ms,checkpoint_ms,total_ms,destroy_ms,changed,verified,detail");

    public int Failures => failures;

    public void Info(int files, int bytes, string detail) =>
        Write("info", "-", null, null, files, bytes, null, null, null, null, null, null, detail);

    public void Warmup(TrialResult trial, int files, int bytes)
    {
        checks++;
        if (!trial.Verified) failures++;
        Write("warmup", trial.Shape, trial.Concurrency, null, files, bytes, trial.ForkMs, trial.CheckpointMs,
            trial.TotalMs, trial.DestroyMs, trial.Changed, trial.Verified, "excludedFromScore;" + trial.Detail);
    }

    public void Trial(TrialResult trial, int files, int bytes)
    {
        checks++;
        if (!trial.Verified) failures++;
        Write("trial", trial.Shape, trial.Concurrency, trial.Repeat, files, bytes, trial.ForkMs, trial.CheckpointMs,
            trial.TotalMs, trial.DestroyMs, trial.Changed, trial.Verified, trial.Detail);
    }

    public void Score(int concurrency, int repeats, int files, int bytes, double score, bool valid, string detail) =>
        Write("score", "all", concurrency, repeats, files, bytes, null, null, score, null, null, valid, detail);

    public void Selected(int concurrency, int files, int bytes, double score, string detail) =>
        Write("selected", "all", concurrency, null, files, bytes, null, null, score, null, null, true, detail);

    public void Verify(TrialResult verification, int files, int bytes)
    {
        checks++;
        if (!verification.Verified) failures++;
        Write("verify", verification.Shape, verification.Concurrency, verification.Repeat, files, bytes, verification.ForkMs,
            verification.CheckpointMs, verification.TotalMs, verification.DestroyMs, verification.Changed, verification.Verified,
            verification.Detail);
    }

    private static string Number(double value) => value.ToString("F3", CultureInfo.InvariantCulture);

    private void Write(string phase, string shape, int? concurrency, int? repeat, int files, int bytes,
        double? fork, double? checkpoint, double? total, double? destroy, int? changed, bool? verified, string detail)
    {
        string row = string.Join(',',
            Escape(phase), Escape(shape), concurrency?.ToString(CultureInfo.InvariantCulture) ?? "",
            repeat?.ToString(CultureInfo.InvariantCulture) ?? "", files.ToString(CultureInfo.InvariantCulture),
            bytes.ToString(CultureInfo.InvariantCulture), fork is { } f ? Number(f) : "",
            checkpoint is { } c ? Number(c) : "", total is { } t ? Number(t) : "", destroy is { } d ? Number(d) : "",
            changed?.ToString(CultureInfo.InvariantCulture) ?? "", verified is { } v ? (v ? "true" : "false") : "",
            Escape(detail));
        Console.WriteLine(row);
    }

    private static string Escape(string value)
    {
        string text = value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return text.IndexOfAny([',', '"']) < 0 ? text : "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public int Summarize(string? selected)
    {
        if (failures == 0)
            Console.Error.WriteLine("forkmatrix: all " + checks.ToString(CultureInfo.InvariantCulture) + " checks passed" +
                (selected == null ? "" : " (selected concurrency " + selected + ")"));
        else
            Console.Error.WriteLine("forkmatrix: " + failures.ToString(CultureInfo.InvariantCulture) + " of " +
                checks.ToString(CultureInfo.InvariantCulture) + " checks failed" +
                (selected == null ? "" : " (selected concurrency " + selected + ")"));
        return failures == 0 ? 0 : 1;
    }
}
