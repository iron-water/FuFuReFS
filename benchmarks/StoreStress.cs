using System.Globalization;
using FuFuReFS.Store;

// These settings belong to the bounded benchmark fixtures. They are never library defaults.
internal static class StoreStress
{
    internal static StoreOptions Configure(string variable, out int workers)
    {
        workers = 0;
        var options = new StoreOptions();
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } configured) return options;
        ThreadPool.GetMaxThreads(out int maximum, out _);
        ThreadPool.GetMinThreads(out int minimum, out int io);
        bool max = configured == "max";
        if (max) workers = int.MaxValue;
        else if (!int.TryParse(configured, NumberStyles.None, CultureInfo.InvariantCulture, out workers) || workers < 1 || workers > maximum)
            throw new ArgumentException($"{variable} must be max or a positive, supported worker count");
        // A Parallel.For upper bound does not require pre-creating that many OS threads.
        int floor = Math.Max(minimum, max ? Math.Min(256, maximum) : workers);
        if (!ThreadPool.SetMinThreads(floor, io)) throw new InvalidOperationException("Thread pool minimum rejected");
        Console.Error.WriteLine($"{variable}={configured}, copy limit={workers}, thread pool min={floor}, max={maximum}");
        options = options with
        {
            CloneOptions = options.CloneOptions with { MaxParallelism = workers },
            ReadIndexCacheEntries = int.MaxValue, UseJournalNames = true, JournalScanLimit = int.MaxValue
        };
        return !max ? options : options with
        {
            CloneOptions = options.CloneOptions with { CopyBufferBytes = Array.MaxLength },
            ShareWholeFiles = true, SharedSmallFileEntries = int.MaxValue,
            SharedSmallFileReadBytes = long.MaxValue, ForkReadAheadBytes = long.MaxValue
        };
    }
}
