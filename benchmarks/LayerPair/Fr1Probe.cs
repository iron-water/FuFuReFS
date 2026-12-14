using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using FuFuReFS.Store;

// Diagnostic samples never contribute to paired.csv. Read the same bytes with the same outer call boundary.
internal static class Fr1Probe
{
    internal sealed record Sample(double call_ms, long loads, long validations, string file_sha256);
    internal sealed record Report(int cache_entries, Sample[] repeated, Sample[] reopened);

    internal static byte[] Read(SnapshotStore store)
    {
        using var file = store.OpenRead(store.Head("lane"), "d000/f001.py");
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static Sample Measure(SnapshotStore store)
    {
        long start = Stopwatch.GetTimestamp();
        var bytes = Read(store);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var stats = store.TakeTimings();
        long Count(StorePhase phase) => stats.Where(s => s.Phase == phase).Sum(s => s.Calls);
        return new(elapsed, Count(StorePhase.LoadIndex), Count(StorePhase.ValidateReadIndex),
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    internal static void Reopen(string path, StoreOptions options)
    {
        if (!File.Exists(Path.Combine(path, "format"))) throw new DirectoryNotFoundException(path);
        var store = SnapshotStore.Open(path, options);
        Console.WriteLine(JsonSerializer.Serialize(new[] { Measure(store), Measure(store) }));
    }

    internal static Report Run(SnapshotStore store, string expected)
    {
        var repeated = Enumerable.Range(0, 5).Select(_ => Measure(store)).ToArray();
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Fr1Probe).Assembly.Location);
        start.ArgumentList.Add("fr1-reopen");
        start.ArgumentList.Add(store.Root);
        using var child = Process.Start(start)!;
        string text = child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        if (child.ExitCode != 0 || JsonSerializer.Deserialize<Sample[]>(text) is not { Length: 2 } reopened ||
            repeated.Concat(reopened).Any(r => r.file_sha256 != expected))
            throw new InvalidDataException("FR1 repeated or reopened read failed verification");
        return new(store.Options.ReadIndexCacheEntries, repeated, reopened);
    }
}
