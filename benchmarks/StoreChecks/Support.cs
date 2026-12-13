using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace FuFuReFS.Store.Checks;

/// <summary>CSV writer plus pass/fail accounting. Rows: command,phase,item,ok,ms,count,detail.</summary>
internal sealed class Report
{
    private readonly object gate = new();
    private int checks;
    private int failures;

    public Report() => Console.WriteLine("command,phase,item,ok,ms,count,detail");

    public int Failures { get { lock (gate) return failures; } }

    public void Check(string command, string item, bool ok, string detail = "")
    {
        lock (gate)
        {
            checks++;
            if (!ok) failures++;
        }
        Row(command, "check", item, ok ? "true" : "false", "", "", detail);
    }

    public void Time(string command, string phase, string item, double milliseconds, long? count = null, string detail = "")
        => Row(command, phase, item, "", milliseconds.ToString("F3", CultureInfo.InvariantCulture),
            count?.ToString(CultureInfo.InvariantCulture) ?? "", detail);

    public void Info(string command, string item, string detail) => Row(command, "info", item, "", "", "", detail);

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
            ? "store-checks: all " + total.ToString(CultureInfo.InvariantCulture) + " checks passed"
            : "store-checks: " + failed.ToString(CultureInfo.InvariantCulture) + " of " + total.ToString(CultureInfo.InvariantCulture) + " checks failed");
        return failed == 0 ? 0 : 1;
    }

    private void Row(string command, string phase, string item, string ok, string ms, string count, string detail)
    {
        string row = string.Join(',', Escape(command), phase, Escape(item), ok, ms, count, Escape(detail));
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
    public static double Ms(Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        watch.Stop();
        return watch.Elapsed.TotalMilliseconds;
    }

    public static (double Ms, T Result) Measure<T>(Func<T> action)
    {
        var watch = Stopwatch.StartNew();
        T result = action();
        watch.Stop();
        return (watch.Elapsed.TotalMilliseconds, result);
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
        values.TryGetValue(name, out string? value) && (value is null || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

    public int Int(string name, int fallback)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgumentException("--" + name + " expects an integer");
        return result;
    }

    public int Positive(string name, int fallback, int maximum)
    {
        int value = Int(name, fallback);
        if (value < 1 || value > maximum)
            throw new ArgumentOutOfRangeException("--" + name, value, "must be between 1 and " + maximum.ToString(CultureInfo.InvariantCulture));
        return value;
    }

    public int[] IntList(string name, params int[] fallback)
    {
        if (!values.TryGetValue(name, out string? value)) return fallback;
        if (value is null) throw new ArgumentException("--" + name + " expects a comma separated list");
        int[] list = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && number > 0
                ? number
                : throw new ArgumentException("--" + name + " expects positive integers"))
            .ToArray();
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
        string root = Path.Combine(full, "ff-storechecks-" + command + "-" + Guid.NewGuid().ToString("N")[..12]);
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
            Console.Error.WriteLine("store-checks: kept isolated root " + Root);
            return;
        }
        try
        {
            DeleteTree(Root);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("store-checks: cleanup failed (" + exception.GetType().Name + ": " + exception.Message + "); inspect " + Root);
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

/// <summary>Deterministic small files. Content is fNNNNNN:vVERSION:payload so a generation can be checked without source data.</summary>
internal static class Data
{
    public static readonly DateTime Stamp = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static string Relative(int index) => Path.Combine(
        "d" + (index / 10).ToString("D3", CultureInfo.InvariantCulture),
        "f" + index.ToString("D6", CultureInfo.InvariantCulture) + ".txt");

    public static string Content(int index, int version) =>
        "f" + index.ToString("D6", CultureInfo.InvariantCulture) +
        ":v" + version.ToString(CultureInfo.InvariantCulture) +
        ":" + new string((char)('a' + index % 26), 48);

    public static void Seed(string source, int files)
    {
        Directory.CreateDirectory(source);
        for (int index = 0; index < files; index++)
        {
            string path = Path.Combine(source, Relative(index));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Content(index, 0));
            File.SetLastWriteTimeUtc(path, Stamp);
        }
    }

    public static void Write(string root, int index, int version)
    {
        string path = Path.Combine(root, Relative(index));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Content(index, version));
    }

    public static bool TryRead(string root, int index, out int version)
    {
        version = int.MinValue;
        string path = Path.Combine(root, Relative(index));
        return File.Exists(path) && TryParse(File.ReadAllText(path), index, out version);
    }

    public static bool TryParse(string text, int index, out int version)
    {
        version = int.MinValue;
        string[] parts = text.Split(':');
        return parts.Length >= 3 && parts[0].Length >= 2 && parts[0][0] == 'f' &&
            int.TryParse(parts[0].AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) && parsed == index &&
            parts[1].Length >= 2 && parts[1][0] == 'v' &&
            int.TryParse(parts[1].AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out version);
    }
}

internal static class Verify
{
    /// <summary>Returns an empty string when every file matches; otherwise up to six mismatches.</summary>
    public static string RootTree(string root, int files, Func<int, int> expected)
    {
        var failures = new List<string>();
        for (int index = 0; index < files; index++)
        {
            bool ok = Data.TryRead(root, index, out int version) && version == expected(index);
            if (ok) continue;
            failures.Add("f" + index.ToString(CultureInfo.InvariantCulture) + "=" +
                (version == int.MinValue ? "missing" : version.ToString(CultureInfo.InvariantCulture)));
            if (failures.Count >= 6) break;
        }
        return string.Join(';', failures);
    }

    public static string Generation(SnapshotStore store, GenerationId id, int files, Func<int, int> expected)
    {
        var failures = new List<string>();
        for (int index = 0; index < files; index++)
        {
            int version = int.MinValue;
            bool ok = Read(store, id, Data.Relative(index), out string text) && Data.TryParse(text, index, out version);
            if (ok && version == expected(index)) continue;
            failures.Add("f" + index.ToString(CultureInfo.InvariantCulture) + "=" +
                (ok ? version.ToString(CultureInfo.InvariantCulture) : text));
            if (failures.Count >= 6) break;
        }
        return string.Join(';', failures);
    }

    public static bool Read(SnapshotStore store, GenerationId id, string relativePath, out string text)
    {
        text = "";
        try
        {
            using var stream = store.OpenRead(id, relativePath);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            return true;
        }
        catch (Exception exception)
        {
            text = exception.GetType().Name + ": " + exception.Message;
            return false;
        }
    }
}

internal static class StoreRelease
{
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
}

internal static class Workspaces
{
    public static string Close(Workspace workspace, bool destroy)
    {
        string error = "";
        if (destroy)
        {
            try { workspace.Destroy(); }
            catch (Exception exception) { error = "destroy " + exception.GetType().Name + ": " + exception.Message; }
        }
        string release = StoreRelease.Release(workspace);
        if (release.Length == 0) return error;
        return error.Length == 0 ? "release " + release : error + "; release " + release;
    }
}

internal static class Errors
{
    public static string? First(string?[] errors)
    {
        for (int index = 0; index < errors.Length; index++)
            if (errors[index] is { } error)
                return "[" + index.ToString(CultureInfo.InvariantCulture) + "] " + error;
        return null;
    }
}

/// <summary>Restarts this assembly as a child process (the apphost or dotnet + entry assembly).</summary>
internal static class Self
{
    public static ProcessStartInfo ChildInfo(IEnumerable<string> arguments)
    {
        string? host = Environment.ProcessPath;
        if (string.IsNullOrEmpty(host)) throw new InvalidOperationException("Environment.ProcessPath is unavailable; run the built executable.");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            string entry = Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("Entry assembly path is unavailable.");
            info.ArgumentList.Add(entry);
        }
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
