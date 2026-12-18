using System.Buffers;
using System.Diagnostics;

namespace FuFuReFS;

/// <summary>Elapsed is wall time. Other durations are summed across workers and can exceed Elapsed.</summary>
public sealed record OperationTimings(TimeSpan Elapsed, TimeSpan Enumeration, TimeSpan Creation,
    TimeSpan BlockClone, TimeSpan PhysicalCopy, TimeSpan Timestamps, TimeSpan Links, TimeSpan Verification,
    TimeSpan Deletion, long EntriesEnumerated, long BytesCompared);

public static partial class ReFS
{
    private enum Phase { Enumeration, Creation, BlockClone, PhysicalCopy, Timestamps, Links, Verification, Deletion }

    // Each worker updates its own counters, merged once at worker exit.
    private sealed class Meter
    {
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly long[] ticks = new long[8];
        private long entries;
        internal long Compared;

        internal readonly struct Scope(Meter meter, Phase phase) : IDisposable
        {
            private readonly long begin = Stopwatch.GetTimestamp();
            public void Dispose() => meter.ticks[(int)phase] += Stopwatch.GetTimestamp() - begin;
        }

        internal Scope Time(Phase phase) => new(this, phase);
        internal IEnumerable<T> Enumerate<T>(IEnumerable<T> items)
        {
            IEnumerator<T> iterator;
            using (Time(Phase.Enumeration)) iterator = items.GetEnumerator();
            using var lifetime = iterator;
            while (true)
            {
                using (Time(Phase.Enumeration))
                {
                    if (!iterator.MoveNext()) yield break;
                    entries++;
                }
                yield return iterator.Current;
            }
        }

        internal void Add(Meter other)
        {
            for (int i = 0; i < ticks.Length; i++) ticks[i] += other.ticks[i];
            entries += other.entries;
            Compared += other.Compared;
        }

        private TimeSpan Duration(Phase phase) => Stopwatch.GetElapsedTime(0, ticks[(int)phase]);
        internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(start);
        internal OperationTimings Finish() => new(Elapsed, Duration(Phase.Enumeration),
            Duration(Phase.Creation), Duration(Phase.BlockClone), Duration(Phase.PhysicalCopy), Duration(Phase.Timestamps),
            Duration(Phase.Links), Duration(Phase.Verification), Duration(Phase.Deletion), entries, Compared);
    }

    private static bool SameContents(string a, string b, long size, Meter? meter, CancellationToken ct)
    {
        using var time = meter?.Time(Phase.Verification);
        // All reads go into our paired pooled buffer. Avoid two private 4 KiB buffers per file.
        using var left = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        using var right = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        if (left.Length != size || right.Length != size) return false;
        if (size == 0) return true;
        // Same physical inode on the same volume is guaranteed byte-identical while both handles deny writers.
        // Do NOT skip reads via FSCTL_GET_RETRIEVAL_POINTERS for distinct files: ReFS defers allocate-on-write
        // until dirty cache pages flush, so an unflushed CoW edit still reports the old shared LCN.
        if (OperatingSystem.IsWindows() &&
            Native.TryFileIdentity(left.SafeFileHandle, out ulong leftVol) is Guid lid &&
            Native.TryFileIdentity(right.SafeFileHandle, out ulong rightVol) is Guid rid &&
            leftVol != 0 && leftVol == rightVol && lid == rid)
            return true;
        int block = (int)Math.Min(size, 65536);
        var bytes = ArrayPool<byte>.Shared.Rent(block * 2);
        try
        {
            while (size > 0)
            {
                ct.ThrowIfCancellationRequested();
                int length = (int)Math.Min(block, size);
                var x = bytes.AsSpan(0, length);
                var y = bytes.AsSpan(block, length);
                left.ReadExactly(x);
                right.ReadExactly(y);
                if (meter != null) meter.Compared += length;
                if (!x.SequenceEqual(y)) return false;
                size -= length;
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }
}
