namespace FuFuReFS;

internal static class AtomicFiles
{
    private const int LockTimeoutMilliseconds = 10_000;
    private const int LockRetryMilliseconds = 50;

    /// <summary>Writes <paramref name="target"/> through a random sibling temp file so readers only ever see complete content.</summary>
    internal static void Write(string target, Action<Stream> write, bool overwrite = true, Action<string, string>? publish = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        ArgumentNullException.ThrowIfNull(write);
        var full = Path.GetFullPath(target);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("Target has no directory.", nameof(target));
        // Sibling name ".<file>.<guid>.tmp" keeps the temp file on the same volume, so File.Move is a single atomic rename.
        var temp = Path.Combine(directory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            if (publish == null) File.Move(temp, full, overwrite);
            else publish(temp, full);
            created = false;
        }
        catch
        {
            if (created) TryDelete(temp);
            throw;
        }
    }

    /// <summary>Takes an exclusive lock file; the file is intentionally never deleted, so contenders always contend on one file.</summary>
    internal static FileStream Lock(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path);
        var deadline = Environment.TickCount64 + LockTimeoutMilliseconds;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 && Environment.TickCount64 < deadline)
            {
                ct.WaitHandle.WaitOne(LockRetryMilliseconds);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
