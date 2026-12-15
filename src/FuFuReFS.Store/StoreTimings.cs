using System.Diagnostics;

namespace FuFuReFS.Store;

/// <summary>Save covers staging file data. PublishManifest covers manifest publication.
/// ReserveCopies, Preflight and CopyFiles are nested within Apply. On a large single-file edit or
/// journal-backed initial import, Save can overlap Scan. Import batches and the journal fence count
/// as separate Save calls. Bulk Save may overlap manifest encoding in PublishManifest. Do not sum
/// overlapping or nested wall times.</summary>
public enum StorePhase
{
    Scan, Save, Apply, LoadIndex, PublishManifest, ValidateReadIndex, BindFork, ReserveCopies, Preflight, CopyFiles,
    MoveToPool, MoveFromPool, BindRecycled, WriteBinding, RepairVerification, ShareSmallFiles, LoadSmallHints, SaveSmallHints
}

/// <summary>Totals for one phase. WallTime sums elapsed time per call. ParallelWorkerTime sums elapsed time
/// across parallel file workers, including I/O waits. HashTime and CopyTime are subsets, not extra wall time.
/// HashedBytes counts file payloads (scan, staging verification or apply validation), excluding manifest checksums.</summary>
public sealed record StorePhaseTiming(StorePhase Phase, long Calls, TimeSpan WallTime, TimeSpan ParallelWorkerTime,
    TimeSpan HashTime, TimeSpan CopyTime, long HashedBytes, long ClonedBytes, long CopiedBytes,
    long ReferenceLimitFallbacks, long JournalRecords, long FallbackCount, string? LastFallbackReason)
{
    /// <summary>Bytes read after block cloning. Charged to Apply, not to copied or hashed bytes.</summary>
    public long ReadAheadBytes { get; init; }
}

public sealed partial class SnapshotStore
{
    // Bounded by the number of phases, even if the caller never collects the results.
    private readonly Dictionary<StorePhase, StorePhaseTiming>? timings;

    /// <summary>Atomically returns and clears completed phases for this store instance, including concurrent
    /// calls and failed attempts. Empty unless StoreOptions.CollectTimings was enabled. Sample between operations
    /// on a dedicated instance to isolate one call. In-flight phases appear when they finish.</summary>
    public IReadOnlyList<StorePhaseTiming> TakeTimings()
    {
        if (timings == null) return Array.Empty<StorePhaseTiming>();
        lock (timings)
        {
            var result = timings.Values.ToArray();
            timings.Clear();
            return result;
        }
    }

    private PhaseMeter? Measure(StorePhase phase) => timings == null ? null : new(timings, phase);
    internal void MovePoolTree(string from, string to, StorePhase phase)
    {
        using var meter = Measure(phase);
        Directory.Move(from, to);
    }

    // Per-partition counters avoid synchronization on the file path. Preserve raw ticks until reduction.
    private class FileMeter
    {
        internal readonly long Start = Stopwatch.GetTimestamp();
        internal long HashTicks, CopyTicks, HashedBytes, ClonedBytes, CopiedBytes, ReadAheadBytes, ReferenceLimitFallbacks;

        internal string Hash(string path, CancellationToken ct)
        {
            long start = Stopwatch.GetTimestamp();
            string result = ReFS.HashFile(path, ct, out long bytes);
            Hashed(start, bytes);
            return result;
        }

        internal void Hashed(long start, long bytes)
        {
            HashTicks += Stopwatch.GetTimestamp() - start;
            HashedBytes += bytes;
        }

        internal void Copied(long start, CloneReport report)
        {
            CopyTicks += Stopwatch.GetTimestamp() - start;
            ClonedBytes += report.ClonedBytes;
            CopiedBytes += report.CopiedBytes;
            ReferenceLimitFallbacks += report.ReferenceLimitFallbacks;
        }
    }

    private sealed class PhaseMeter(Dictionary<StorePhase, StorePhaseTiming> results, StorePhase phase) : FileMeter, IDisposable
    {
        private long workerTicks;
        internal long JournalRecords;
        internal TimeSpan PriorWork;
        internal string? FallbackReason;

        internal void AddWorker(FileMeter worker)
        {
            long elapsed = Stopwatch.GetTimestamp() - worker.Start;
            lock (this)
            {
                workerTicks += elapsed;
                HashTicks += worker.HashTicks;
                CopyTicks += worker.CopyTicks;
                HashedBytes += worker.HashedBytes;
                ClonedBytes += worker.ClonedBytes;
                CopiedBytes += worker.CopiedBytes;
                ReadAheadBytes += worker.ReadAheadBytes;
                ReferenceLimitFallbacks += worker.ReferenceLimitFallbacks;
            }
        }

        public void Dispose()
        {
            var elapsed = PriorWork + Stopwatch.GetElapsedTime(Start);
            lock (results)
            {
                var old = results.GetValueOrDefault(phase);
                results[phase] = new(phase, (old?.Calls ?? 0) + 1, (old?.WallTime ?? default) + elapsed,
                    (old?.ParallelWorkerTime ?? default) + Stopwatch.GetElapsedTime(0, workerTicks),
                    (old?.HashTime ?? default) + Stopwatch.GetElapsedTime(0, HashTicks),
                    (old?.CopyTime ?? default) + Stopwatch.GetElapsedTime(0, CopyTicks),
                    (old?.HashedBytes ?? 0) + HashedBytes, (old?.ClonedBytes ?? 0) + ClonedBytes,
                    (old?.CopiedBytes ?? 0) + CopiedBytes, (old?.ReferenceLimitFallbacks ?? 0) + ReferenceLimitFallbacks,
                    (old?.JournalRecords ?? 0) + JournalRecords, (old?.FallbackCount ?? 0) + (FallbackReason == null ? 0 : 1),
                    FallbackReason ?? old?.LastFallbackReason)
                    { ReadAheadBytes = (old?.ReadAheadBytes ?? 0) + ReadAheadBytes };
            }
        }
    }
}
