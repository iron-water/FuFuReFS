using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FuFuReFS;

// Stage 0 measurement tools. Each experiment creates one unique ff-plan-* root below --parent,
// writes CSV rows to stdout and diagnostics to stderr, and deletes only that root on success.
internal static class Program
{
    private const string UsageText = """
        Planning <experiment> [options]

        Stage 0 experiments (see benchmarks/Planning/README.md):
          e1-usn        USN reason bits for 20 operations, then an independent journal read
          e2-clone      clone cost of real repositories, worktree and robocopy comparisons
          e3-buildcache build-cache behaviour before and after path changes
          e4-refs       first reference-limit fallback, second-level clones and rotation
          e5-footprint  ten workspace copies and their actual footprint on two volumes

        Every experiment creates one unique ff-plan-* directory below --parent and removes
        only that directory after a successful run. Pass --keep to retain it. Diagnostics go
        to stderr; the CSV goes to stdout. No experiment changes journal or volume settings.
        """;

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.Error.WriteLine(UsageText);
            return args.Length == 0 ? 2 : 0;
        }
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "e1-usn" => E1Usn.Run(new Args(args.Skip(1), "keep", "wait")),
                "e2-clone" => E2Clone.Run(new Args(args.Skip(1), "keep", "matrix", "git", "robocopy")),
                "e3-buildcache" => E3BuildCache.Run(new Args(args.Skip(1), "keep")),
                "e4-refs" => E4ReferenceLimit.Run(new Args(args.Skip(1), "keep", "continue-after-fallback")),
                "e5-footprint" => E5Footprint.Run(new Args(args.Skip(1), "keep")),
                _ => throw new ArgumentException("Unknown experiment '" + args[0] + "'. Use --help."),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("FAILED: " + e.Message);
            if (e is not (ArgumentException or NotSupportedException or PlatformNotSupportedException))
                Console.Error.WriteLine(e);
            return 1;
        }
    }
}

/// <summary>Minimal --name value / --flag parser. Flags are declared by each experiment.</summary>
internal sealed class Args
{
    private readonly Dictionary<string, List<string>> values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> flags;

    public Args(IEnumerable<string> arguments, params string[] flagNames)
    {
        flags = new HashSet<string>(flagNames, StringComparer.OrdinalIgnoreCase);
        string[] list = arguments.ToArray();
        for (int i = 0; i < list.Length; i++)
        {
            string text = list[i];
            if (text.Length <= 2 || !text.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Unexpected argument '" + text + "'. Options use --name or --name=value.");
            string name = text[2..];
            string? value = null;
            int equals = name.IndexOf('=');
            if (equals >= 0)
            {
                value = name[(equals + 1)..];
                name = name[..equals];
            }
            if (name.Length == 0) throw new ArgumentException("Empty option name.");
            if (value is null && !flags.Contains(name))
            {
                if (i + 1 >= list.Length || list[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Missing value for --" + name + ".");
                value = list[++i];
            }
            if (!values.TryGetValue(name, out var items)) values[name] = items = [];
            items.Add(value ?? "");
        }
    }

    public string? Get(string name) => values.TryGetValue(name, out var items) ? items[^1] : null;

    public string Required(string name) =>
        Get(name) is { Length: > 0 } value ? value : throw new ArgumentException("--" + name + " is required.");

    public string Get(string name, string fallback) => Get(name) ?? fallback;

    public IReadOnlyList<string> All(string name) => values.TryGetValue(name, out var items) ? items : [];

    public bool Flag(string name) => values.ContainsKey(name);

    public int Int(string name, int fallback)
    {
        string? value = Get(name);
        if (value is null) return fallback;
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            throw new ArgumentException("--" + name + " must be an integer: " + value);
        return parsed;
    }

    public void EnsureOnly(params string[] allowed)
    {
        var known = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        foreach (string name in values.Keys)
            if (!known.Contains(name)) throw new ArgumentException("Unknown option --" + name + ".");
    }
}

/// <summary>A unique isolated directory tree. It never removes the caller-supplied parent.</summary>
internal sealed class PlanRoot : IDisposable
{
    private readonly bool keep;
    public string FullPath { get; }
    public bool Completed { get; set; }

    public PlanRoot(string parent, string experiment, bool keep)
    {
        string full = Path.GetFullPath(parent);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Parent directory not found: " + full);
        string candidate;
        do
        {
            candidate = Path.Combine(full, "ff-plan-" + experiment + "-" + Guid.NewGuid().ToString("N")[..12]);
        }
        while (Directory.Exists(candidate) || File.Exists(candidate));
        Directory.CreateDirectory(candidate);
        FullPath = candidate;
        this.keep = keep;
        Console.Error.WriteLine($"Planning root: {candidate}");
    }

    public string Sub(string name)
    {
        string path = Path.Combine(FullPath, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        if (keep)
        {
            Console.Error.WriteLine("Kept planning root: " + FullPath);
            return;
        }
        if (!Completed)
        {
            Console.Error.WriteLine("Run did not complete; kept planning root for inspection: " + FullPath);
            return;
        }
        try
        {
            ReFS.DeleteDirectory(FullPath);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"Cleanup failed ({e.Message}); kept planning root: {FullPath}");
        }
    }
}

internal readonly record struct BenchTime(double Ms, long AllocatedBytes);

internal static class Bench
{
    public static BenchTime Time(Action action)
    {
        long allocated = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        action();
        return new(Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetTotalAllocatedBytes(true) - allocated);
    }
}

/// <summary>CSV field formatting. Rows go to stdout so they can be redirected like the existing benchmarks.</summary>
internal static class Csv
{
    public static void Header(params string[] names) => Console.WriteLine(string.Join(",", names));

    public static void Write(params object?[] fields) => Console.WriteLine(string.Join(",", fields.Select(Field)));

    private static string Field(object? value) => value switch
    {
        null => "",
        double number => number.ToString("F3", CultureInfo.InvariantCulture),
        float number => number.ToString("F3", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        _ => Escape(Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""),
    };

    private static string Escape(string text) =>
        text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
}

internal readonly record struct TreeStats(long Files, long Directories, long Bytes);

internal static class Trees
{
    /// <summary>Walks a tree without following reparse points.</summary>
    public static TreeStats Count(string root)
    {
        long files = 0, directories = 0, bytes = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) files++;
                else if ((attributes & FileAttributes.Directory) != 0) { directories++; pending.Push(entry); }
                else { files++; bytes += new FileInfo(entry).Length; }
            }
        }
        return new(files, directories, bytes);
    }

    /// <summary>Returns up to <paramref name="count"/> regular files relative to the root, sorted and evenly spaced.</summary>
    public static string[] Sample(string root, int count)
    {
        var all = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(entry); continue; }
                all.Add(Path.GetRelativePath(root, entry));
            }
        }
        all.Sort(StringComparer.Ordinal);
        if (count <= 0) return [];
        if (all.Count <= count) return all.ToArray();
        var sample = new string[count];
        for (int i = 0; i < count; i++) sample[i] = all[(int)((long)i * all.Count / count)];
        return sample;
    }

    /// <summary>Number of sampled files whose content differs or is missing in the copy.</summary>
    public static int CompareContent(string source, string copy, IReadOnlyList<string> sample)
    {
        int mismatches = 0;
        foreach (string relative in sample)
        {
            string left = Path.Combine(source, relative), right = Path.Combine(copy, relative);
            try
            {
                if (!File.Exists(right) || new FileInfo(left).Length != new FileInfo(right).Length ||
                    !Sha256(left).AsSpan().SequenceEqual(Sha256(right)))
                    mismatches++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                mismatches++;
            }
        }
        return mismatches;
    }

    /// <summary>Number of sampled files whose length or last-write timestamp differs from the source.</summary>
    public static int CompareMetadata(string source, string copy, IReadOnlyList<string> sample)
    {
        int mismatches = 0;
        foreach (string relative in sample)
        {
            var left = new FileInfo(Path.Combine(source, relative));
            var right = new FileInfo(Path.Combine(copy, relative));
            if (!right.Exists || left.Length != right.Length || left.LastWriteTimeUtc != right.LastWriteTimeUtc) mismatches++;
        }
        return mismatches;
    }

    public static bool SameFile(string left, string right) =>
        File.Exists(left) && File.Exists(right) && new FileInfo(left).Length == new FileInfo(right).Length &&
        Sha256(left).AsSpan().SequenceEqual(Sha256(right));

    private static byte[] Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return SHA256.HashData(stream);
    }
}

internal readonly record struct CommandResult(int ExitCode, double Ms, int Lines, bool TimedOut, string Output, string LogPath);

internal static class Commands
{
    /// <summary>Runs a user-supplied command through cmd.exe or /bin/sh with the given working directory.</summary>
    public static CommandResult Run(string command, string workingDirectory, string logPath, TimeSpan timeout)
    {
        bool windows = OperatingSystem.IsWindows();
        string shell = windows ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : "/bin/sh";
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory,
            CreateNoWindow = true,
        };
        if (windows)
        {
            // cmd /s removes precisely the outside quotes. ArgumentList would pass literal backslashes
            // before the inner quotes and corrupt the operands of git and robocopy.
            start.Arguments = "/d /s /c \"" + command + "\"";
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
        }
        long started = Stopwatch.GetTimestamp();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the shell: " + shell);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        bool timedOut = !process.WaitForExit((int)Math.Min(int.MaxValue, Math.Max(1, timeout.TotalMilliseconds)));
        if (timedOut)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
        }
        process.WaitForExit();
        double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        string output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
        File.WriteAllText(logPath,
            $"command: {command}{Environment.NewLine}cwd: {workingDirectory}{Environment.NewLine}" +
            $"exit: {(timedOut ? "timeout" : process.ExitCode.ToString(CultureInfo.InvariantCulture))}{Environment.NewLine}" +
            $"elapsed ms: {ms:F3}{Environment.NewLine}----{Environment.NewLine}{output}");
        int lines = output.Length == 0 ? 0 : output.Count(c => c == '\n') + (output[^1] == '\n' ? 0 : 1);
        return new(timedOut ? -1 : process.ExitCode, ms, lines, timedOut, output, Path.GetFullPath(logPath));
    }

    public static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}

internal static class Security
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevation = 20;

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out nint token)) return false;
        try
        {
            return GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) && elevated != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(nint process, uint access, out nint token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(nint token, int informationClass, out int information, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
