using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
[assembly: InternalsVisibleTo("FuFuReFS.Store")]

namespace FuFuReFS;

public static partial class ReFS
{
    internal static TreeEntry CaptureLink(string root, string path, bool directory, Guid? id)
    {
        string full = Path.Combine(root, path);
        var target = ResolveMappedLinkTarget(full, directory, new(root, root));
        bool inside = Path.IsPathFullyQualified(target) && Within(target, root);
        var kind = IsJunction(full, directory) ? EntryKind.Junction : directory ? EntryKind.DirectoryLink : EntryKind.FileLink;
        return new(path, kind, FileId: id, LinkTarget: inside ? Path.GetRelativePath(root, target) : target, InternalAbsolute: inside);
    }

    // Store validates source paths per file and prepares private staging parents before dispatch.
    // Select the volume pair once per operation and reuse each worker's copy buffer.
    internal static uint ClusterForTree(string source, string destination, CloneMode mode) =>
        Cluster(source, Path.Combine(destination, "entry"), mode);

    internal sealed class ManifestCopyWorker(uint cluster, CloneOptions options) : IDisposable
    {
        private byte[]? buffer;
        internal Guid? DestinationId { get; set; }
        internal bool SourceReadOnly { get; set; }
        internal CloneReport Copy(string source, string destination, TreeEntry entry, FileAttributes attributes, CancellationToken ct,
            bool trackIdentity = false, FileAttributes? restore = null)
        {
            var timestamp = new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc);
            var report = OperatingSystem.IsWindows()
                ? CopyFileWindows(Native.LongPath(source), Native.LongPath(destination), entry.Length, timestamp.ToFileTimeUtc(),
                    attributes.HasFlag(FileAttributes.SparseFile), cluster, options, ref buffer, false, null, ct, trackIdentity ? this : null, restore)
                : CopyFilePortable(source, destination, timestamp, options, buffer ??= RentPortableBuffer(options), null, ct);
            if (report.CopiedBytes + report.ClonedBytes != entry.Length) throw new IOException("Unexpected snapshot length: " + entry.RelativePath);
            return report;
        }

        // The caller owns the exclusive staging handle through verification and sealing, including failure cleanup.
        internal CloneReport StageWindows(string source, SafeFileHandle output, TreeEntry entry, FileAttributes attributes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var input = Native.OpenStoreFile(Native.LongPath(source));
            if (entry.FileId is Guid id && Native.TryFileIdentity(input) != id)
                throw new IOException("Source replaced during checkpoint: " + entry.RelativePath);
            var timestamp = new DateTime(entry.LastWriteUtcTicks, DateTimeKind.Utc);
            return CopyContentsWindows(input, output, entry.Length, timestamp.ToFileTimeUtc(),
                attributes.HasFlag(FileAttributes.SparseFile), cluster, options, ref buffer, true, null, ct, entry);
        }

        public void Dispose()
        {
            if (buffer != null) System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            buffer = null;
        }
    }

    internal static void RestoreLink(string root, TreeEntry entry)
    {
        var target = entry.LinkTarget ?? throw new InvalidDataException("Missing link target");
        if (entry.InternalAbsolute) target = Path.GetFullPath(target, root);
        CreateLink(Path.Combine(root, entry.RelativePath), target, entry.Kind != EntryKind.FileLink, entry.Kind == EntryKind.Junction);
    }
}
