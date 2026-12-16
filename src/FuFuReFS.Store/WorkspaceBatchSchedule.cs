using System.Diagnostics;

namespace FuFuReFS.Store;

/// <summary>
/// Adaptive width for the rounds of a batch. Width starts at the processor count, grows while rounds look I/O bound
/// and shrinks back when the processor is saturated. Every decision is a hint for scheduling only: it never changes
/// what a phase does, and <see cref="WorkspaceBatchOptions.MaxParallelism"/> stays the hard upper bound.
/// </summary>
internal sealed class WorkspaceBatchScheduler : IDisposable
{
    private const int DefaultMaximum = 16;
    private readonly Process process = Process.GetCurrentProcess();
    private readonly int maximum;
    private readonly bool adaptive;
    private int width;

    internal WorkspaceBatchScheduler(int maxParallelism, int items, bool adaptive)
    {
        this.adaptive = adaptive;
        maximum = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount * 2, 2, DefaultMaximum);
        int start = adaptive ? Math.Clamp(Environment.ProcessorCount, 1, maximum) : maximum;
        width = items > 0 ? Math.Min(start, items) : start;
    }

    /// <summary>How many items the next round may run at the same time.</summary>
    internal int Width => Volatile.Read(ref width);

    /// <summary>Hard upper bound of the width, taken from the options.</summary>
    internal int Maximum => maximum;

    /// <summary>Processor time this process has consumed so far. Only differences are used.</summary>
    internal TimeSpan Cpu
    {
        get
        {
            // A batch disposed while a round is still finishing has no measurement left to give.
            try { return process.TotalProcessorTime; }
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
            catch (InvalidOperationException) { return TimeSpan.Zero; }
        }
    }

    /// <summary>
    /// Process time includes the parallel copy workers inside each fork. Measure against available cores.
    /// A short final round or a timer tick on a tiny operation is not a throughput signal.
    /// </summary>
    internal void Observe(List<int> widths, int slots, int completed, TimeSpan wall, TimeSpan cpu)
    {
        widths.Add(slots);
        if (!adaptive || slots < Width || completed > 0 && wall.TotalMilliseconds < 16) return;
        double utilization = cpu.TotalSeconds / Math.Max(1e-4, wall.TotalSeconds * Environment.ProcessorCount);
        int next;
        if (completed == 0) next = Math.Max(1, slots / 2);
        else if (utilization < 0.60) next = slots + Math.Max(1, slots / 2);
        else if (utilization > 0.90) next = slots - Math.Max(1, slots / 4);
        else next = slots;
        Volatile.Write(ref width, Math.Clamp(next, 1, maximum));
    }

    public void Dispose() => process.Dispose();
}
