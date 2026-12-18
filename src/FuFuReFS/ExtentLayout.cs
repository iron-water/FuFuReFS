using Microsoft.Win32.SafeHandles;

namespace FuFuReFS;

/// <summary>
/// Result of comparing two files' committed on-disk physical extent layouts via <c>FSCTL_GET_RETRIEVAL_POINTERS</c>.
/// Only allocated clusters (<c>LCN &gt;= 0</c>) shared on the same volume are counted as shared.
/// Because ReFS uses delayed allocate-on-write, unflushed buffered writes may still report the prior shared LCN
/// until flushed to the filesystem; do not treat extent sharing alone as proof of byte equality on mutable files.
/// </summary>
public readonly record struct ExtentShareReport(long Length, uint ClusterBytes, long SharedBytes,
    long DistinctBytes, bool SameVolume, bool FullyShared);

public static partial class ReFS
{
    /// <summary>
    /// Inspects how many bytes of <paramref name="first"/> and <paramref name="second"/> share identical allocated
    /// physical clusters on the same Windows volume in O(E1 + E2) time without reading file contents.
    /// Flush dirty writers first if inspecting recently modified Copy-on-Write clones on ReFS.
    /// </summary>
    public static ExtentShareReport InspectSharedExtents(string first, string second)
    {
        string a = Full(first), b = Full(second);
        NoLinks(a);
        NoLinks(b);
        if (!OperatingSystem.IsWindows())
            return new(new FileInfo(a).Length, 0, 0, new FileInfo(a).Length, false, false);

        using var left = Native.OpenRead(Native.LongPath(a));
        using var right = Native.OpenRead(Native.LongPath(b));
        return InspectSharedExtents(left, right, a);
    }

    internal static ExtentShareReport InspectSharedExtents(SafeFileHandle left, SafeFileHandle right, string probePath)
    {
        long leftLen = Native.GetFileSize(left);
        long rightLen = Native.GetFileSize(right);
        var leftId = Native.TryFileIdentity(left, out ulong leftVol);
        var rightId = Native.TryFileIdentity(right, out ulong rightVol);
        bool sameVolume = leftVol != 0 && leftVol == rightVol;
        if (leftLen != rightLen || !sameVolume)
            return new(leftLen, 0, 0, leftLen, sameVolume, false);

        var caps = Probe(probePath);
        uint cluster = caps.ClusterBytes;
        if (leftLen == 0)
            return new(0, cluster, 0, 0, true, true);
        if (leftId is Guid lid && rightId is Guid rid && lid == rid)
            return new(leftLen, cluster, leftLen, 0, true, true);
        if (cluster == 0)
            return new(leftLen, 0, 0, leftLen, true, false);

        if (!Native.TryGetRetrievalPointers(left, out var runsA) || !Native.TryGetRetrievalPointers(right, out var runsB))
            return new(leftLen, cluster, 0, leftLen, true, false);

        CompareExtents(runsA, runsB, leftLen, cluster, out long sharedBytes, out _);
        long distinct = Math.Max(0, leftLen - sharedBytes);
        return new(leftLen, cluster, sharedBytes, distinct, true, sharedBytes == leftLen);
    }

    // Two-pointer O(E1 + E2) extent-run merge. Only allocated LCNs (>= 0) are treated as shared so delayed-allocation
    // virtual ranges (LCN == -1) can never produce a false equality match.
    internal static void CompareExtents(Native.ExtentRun[] a, Native.ExtentRun[] b, long length, uint cluster,
        out long sharedBytes, out long alignedSharedBytes)
    {
        sharedBytes = 0;
        alignedSharedBytes = 0;
        if (a.Length == 0 || b.Length == 0 || length <= 0 || cluster == 0) return;
        long totalClusters = (length + cluster - 1) / cluster;
        long alignedClusters = length / cluster;
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            var ra = a[i];
            var rb = b[j];
            if (ra.StartVcn >= totalClusters || rb.StartVcn >= totalClusters) break;
            long start = Math.Max(ra.StartVcn, rb.StartVcn);
            long end = Math.Min(Math.Min(ra.NextVcn, rb.NextVcn), totalClusters);
            if (start < end && ra.Lcn >= 0 && rb.Lcn >= 0)
            {
                long lcnA = ra.Lcn + (start - ra.StartVcn);
                long lcnB = rb.Lcn + (start - rb.StartVcn);
                if (lcnA == lcnB)
                {
                    long fullEnd = Math.Min(end, alignedClusters);
                    if (start < fullEnd)
                    {
                        long fullBytes = (fullEnd - start) * cluster;
                        alignedSharedBytes += fullBytes;
                        sharedBytes += fullBytes;
                    }
                    if (end > alignedClusters)
                    {
                        long tail = length - alignedClusters * cluster;
                        sharedBytes += tail;
                    }
                }
            }
            if (ra.NextVcn <= rb.NextVcn) i++;
            else j++;
        }
    }
}
