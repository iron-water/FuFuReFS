using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FuFuReFS;
using Microsoft.Win32.SafeHandles;

// Optional E1 experiment. Mirror ChangeJournal's synchronous handles, without changing journal settings.
internal static class E1JournalWait
{
    private const uint ReadUnprivileged = 0x903ab, ReadNamed = 0x900bb;
    private readonly record struct Sample(int Records, int Matched, string Error, double Ms, string Status);

    internal static void Run(string tree, ref int row)
    {
        const string name = "e1-wake.bin";
        string target = Path.Combine(tree, name);
        File.WriteAllText(target, "seed");
        var identity = ReFS.CaptureManifest(tree).GetEntry(name)?.FileId ?? throw new IOException("No probe identity.");
        foreach (bool named in new[] { false, true })
        foreach (bool cancel in new[] { false, true })
        {
            string test = "wait-" + (named ? "named" : "unprivileged") + (cancel ? "-cancel" : "-write");
            try
            {
                var sample = Probe(tree, target, identity, named, cancel);
                Csv.Write(++row, test, 1, sample.Records, sample.Matched, "", "", "", sample.Error, sample.Ms, sample.Status);
            }
            catch (Win32Exception e)
            {
                Csv.Write(++row, test, 1, "", "", "", "", "", $"Win32 {e.NativeErrorCode}: {e.Message}", "", "failed");
            }
        }
    }

    private static Sample Probe(string tree, string file, Guid identity, bool named, bool cancel)
    {
        string volume = ReFS.GetUsnCursor(tree).VolumeId;
        using var handle = CreateFileW(named ? volume.TrimEnd('\\') : volume, named ? 0x80000000 : 0x80, 7, 0, 3,
            named ? 0u : 0x02000000, 0);
        if (handle.IsInvalid) throw new Win32Exception();
        var request = new byte[48];
        var output = new byte[65536];
        BitConverter.TryWriteBytes(request.AsSpan(8), 0x7u);
        BitConverter.TryWriteBytes(request.AsSpan(24), 1UL); // BytesToWaitFor
        request[40] = 2; request[42] = 3;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var cursor = ReFS.GetUsnCursor(tree);
            BitConverter.TryWriteBytes(request, cursor.NextUsn);
            BitConverter.TryWriteBytes(request.AsSpan(32), cursor.JournalId);
            int used = 0, error = 0;
            var reader = new TaskCompletionSource<SafeWaitHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var self = OpenThread(1, false, GetCurrentThreadId()); // THREAD_TERMINATE for CancelSynchronousIo
                if (self.IsInvalid) { reader.SetException(new Win32Exception()); self.Dispose(); return; }
                reader.SetResult(self);
                if (!DeviceIoControl(handle, named ? ReadNamed : ReadUnprivileged, request, request.Length,
                    output, output.Length, out used, 0)) error = Marshal.GetLastPInvokeError();
            }) { IsBackground = true };
            thread.Start();
            using var threadHandle = reader.Task.GetAwaiter().GetResult();
            bool early = thread.Join(60);
            long started = Stopwatch.GetTimestamp();
            try
            {
                if (!early)
                {
                    if (cancel) _ = CancelSynchronousIo(threadHandle);
                    else File.AppendAllText(file, "x");
                    if (!thread.Join(2000)) return new(0, 0, "Timeout", 2000, "timeout");
                }
            }
            finally
            {
                if (thread.IsAlive)
                {
                    _ = CancelSynchronousIo(threadHandle);
                    if (!thread.Join(2000)) throw new TimeoutException("USN probe did not drain after cancellation.");
                }
            }
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (cancel && !early && error == 995) return new(0, 0, "", ms, "cancelled-995");
            if (error != 0) throw new Win32Exception(error);
            if (used < 8 || used > output.Length) throw new InvalidDataException("Invalid USN buffer.");
            int matched = 0, records = 0;
            for (int at = 8; at < used;)
            {
                if (used - at < 76 || BitConverter.ToUInt16(output, at + 4) != 3) throw new InvalidDataException("Expected USN V3.");
                int length = BitConverter.ToInt32(output, at);
                if (length < 76 || length > used - at) throw new InvalidDataException("Truncated USN record.");
                records++;
                if (new Guid(output.AsSpan(at + 8, 16)) == identity) matched++;
                at += length;
            }
            if (!early && !cancel && matched > 0) return new(records, matched, "", ms, "woke-on-probe");
            if (records == 0) return new(0, 0, "No record", ms, "returned-empty");
            if (attempt == 2) return new(records, matched, "Unrelated volume traffic", ms, "inconclusive");
        }
        throw new InvalidOperationException();
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] request, int requestSize, [Out] byte[] output, int capacity, out int bytes, nint overlapped);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CancelSynchronousIo(SafeWaitHandle thread);
    [DllImport("kernel32", SetLastError = true)]
    private static extern SafeWaitHandle OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32")]
    private static extern uint GetCurrentThreadId();
}
