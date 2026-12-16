namespace FuFuReFS;

/// <summary>
/// How <see cref="ReFS.CloneDirectoryFidelity"/> treats regular files that the source shares through hard links.
/// Every link it creates stays inside the destination of that one call: the copy never links to the source and two
/// clones of the same source never share a file with each other.
/// </summary>
public enum FidelityHardLinks
{
    /// <summary>Do not read identities. Every source entry becomes its own independent file.</summary>
    Ignore,
    /// <summary>
    /// Link the materialized members of one source hard-link group to each other inside the copy. When the platform,
    /// the file system or an interrupted source prevents a link, the independent copies are kept and counted.
    /// </summary>
    Preserve,
    /// <summary>Like <see cref="Preserve"/>, but the whole call fails when a group cannot be preserved and verified.</summary>
    Require
}

/// <summary>Explicit switches for <see cref="ReFS.CloneDirectoryFidelity"/>. The default preserves everything it can.</summary>
public sealed record FidelityOptions
{
    /// <summary>Hard-link handling inside the copy (default <see cref="FidelityHardLinks.Preserve"/>).</summary>
    public FidelityHardLinks HardLinks { get; init; } = FidelityHardLinks.Preserve;
    /// <summary>
    /// Restore source directory last-write times once the copy is complete (default true). Like regular-file
    /// timestamps this needs <see cref="CloneOptions.PreserveTimestamps"/>; setting that to false skips both.
    /// </summary>
    public bool PreserveDirectoryTimestamps { get; init; } = true;
    /// <summary>Restore source directory Unix modes on Unix (default true). Windows directories carry no mode.</summary>
    public bool PreserveDirectoryModes { get; init; } = true;
}

/// <summary>
/// Result of <see cref="ReFS.CloneDirectoryFidelity"/>. <see cref="CloneResult"/> reports what the underlying
/// <see cref="ReFS.CloneDirectory"/> copied, including members that were afterwards folded into one hard link.
/// </summary>
public readonly record struct FidelityReport(CloneReport CloneResult)
{
    /// <summary>The hard-link mode this call used.</summary>
    public FidelityHardLinks HardLinks { get; init; }
    /// <summary>Source hard-link groups with at least two members in the finished copy.</summary>
    public long HardLinkGroups { get; init; }
    /// <summary>Members that now share one file inside the copy.</summary>
    public long HardLinksCreated { get; init; }
    /// <summary>Members kept as independent copies because a link could not be created or verified as safe.</summary>
    public long HardLinkCopiesKept { get; init; }
    /// <summary>Source entries whose identity could not be read; they are never matched with another entry.</summary>
    public long HardLinkIdentityFailures { get; init; }
    /// <summary>Set when this platform cannot report file identities, so no group could be preserved.</summary>
    public string? HardLinkUnavailableReason { get; init; }
    /// <summary>Directories whose last-write time was restored from the source.</summary>
    public long DirectoriesTimestamped { get; init; }
    /// <summary>Directories whose Unix mode was restored from the source.</summary>
    public long DirectoryModesRestored { get; init; }
}

public static partial class ReFS
{
    /// <summary>
    /// Opt-in fidelity clone: runs <see cref="CloneDirectory"/> with the same options and then restores the details
    /// a plain clone does not carry. Regular-file data, sparseness, timestamps and Unix modes, and symbolic links and
    /// junctions already come from <see cref="CloneDirectory"/>; this call adds the source hard-link groups inside the
    /// copy and the source directory metadata.
    /// <para>
    /// Hard links are only ever created between two regular files of this call's destination that the platform
    /// reported as one file in the source. The copy never links to a source file, never links two clones together,
    /// and never follows a link while scanning, linking or restoring metadata. A link inside the copy is verified
    /// after it is created; the member is replaced through a temporary name in the same directory so a failure
    /// leaves the copy intact instead of removing it. <see cref="CloneOptions.PreserveTimestamps"/>,
    /// <see cref="CloneOptions.Include"/>, <see cref="CloneOptions.Exclude"/>, <see cref="CloneOptions.Policy"/> and
    /// <see cref="CloneOptions.ManifestSink"/> keep their <see cref="CloneDirectory"/> meaning: a member pruned by a
    /// filter or policy is simply not part of the copy and cannot be part of a group.
    /// </para>
    /// <para>
    /// Keep the source stable and the destination exclusively owned, exactly like <see cref="CloneDirectory"/>. On
    /// failure or cancellation the destination this call created is removed again, including a partially restored
    /// read-only directory mode. A successful call is reported, not transactional: a crash leaves the unpublished
    /// output for the caller to reclaim.
    /// </para>
    /// </summary>
    public static FidelityReport CloneDirectoryFidelity(string source, string destination, CloneOptions? options = null,
        FidelityOptions? fidelity = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        fidelity ??= new FidelityOptions();
        if (!Enum.IsDefined(fidelity.HardLinks)) throw new ArgumentOutOfRangeException(nameof(fidelity), "FidelityOptions.HardLinks is undefined.");
        var (src, dest, o) = Prepare(source, destination, options, cancellationToken);
        if (!Directory.Exists(src)) throw new DirectoryNotFoundException(src);
        ValidateNonOverlapping(src, dest);
        if (Directory.Exists(dest) || File.Exists(dest)) throw new IOException("The destination already exists: " + dest);

        // Scan before copying so an unusable platform or a required identity failure stops before any output exists.
        bool links = fidelity.HardLinks != FidelityHardLinks.Ignore;
        var scan = links ? FidelityGroups.Scan(src, o, fidelity.HardLinks == FidelityHardLinks.Require, cancellationToken)
            : FidelityGroups.Result.Empty;
        var clone = CloneDirectory(src, dest, o, cancellationToken);
        try
        {
            var collapse = new Collapse();
            if (links) CollapseHardLinks(dest, scan.Groups, fidelity.HardLinks, o.PreserveTimestamps, collapse, cancellationToken);
            // After the last write to the tree: creating entries also updates the timestamp of their directory.
            var metadata = RestoreDirectoryMetadata(src, dest, fidelity, o.PreserveTimestamps, cancellationToken);
            return new FidelityReport(clone)
            {
                HardLinks = fidelity.HardLinks,
                HardLinkGroups = collapse.Groups,
                HardLinksCreated = collapse.Created,
                HardLinkCopiesKept = collapse.Kept,
                HardLinkIdentityFailures = scan.IdentityFailures,
                HardLinkUnavailableReason = scan.UnavailableReason,
                DirectoriesTimestamped = metadata.Timestamps,
                DirectoryModesRestored = metadata.Modes
            };
        }
        catch
        {
            try { DeleteClonedTree(dest, o.MaxParallelism); }
            catch { /* Best-effort cleanup of our own output; preserve the original failure. */ }
            throw;
        }
    }

    private sealed class Collapse
    {
        internal long Groups, Created, Kept;
    }

    private readonly record struct MetadataTally(long Timestamps, long Modes);

    // Folds one source hard-link group into hard links between destinations of this same call.
    private static void CollapseHardLinks(string destination, IReadOnlyList<string[]> groups, FidelityHardLinks mode,
        bool timestamps, Collapse tally, CancellationToken ct)
    {
        foreach (var members in groups)
        {
            ct.ThrowIfCancellationRequested();
            FileInfo? anchor = null;
            bool counted = false;
            foreach (string relative in members)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.Combine(destination, relative);
                if (!Within(path, destination)) throw new IOException("Refusing to link outside the copy: " + path);
                var candidate = RegularCopy(path);
                if (candidate is null) continue; // Pruned by a filter, or no longer a regular file in the copy.
                if (anchor is null)
                {
                    anchor = candidate;
                    continue;
                }
                if (!counted)
                {
                    tally.Groups++;
                    counted = true;
                }
                // A stable source gives every member the same length and timestamp. A mismatch means the tree moved
                // under the clone, so folding the two copies into one file would silently pick one version.
                if (candidate.Length != anchor.Length || timestamps && candidate.LastWriteTimeUtc != anchor.LastWriteTimeUtc)
                {
                    if (mode == FidelityHardLinks.Require)
                        throw new IOException("Hard-link members no longer match after cloning: " + path);
                    tally.Kept++;
                    continue;
                }
                // Both names are inside our own freshly created tree; refuse to touch them through a link.
                NoLinks(Path.GetDirectoryName(anchor.FullName)!);
                NoLinks(Path.GetDirectoryName(path)!);
                if (!TryReplaceWithLink(anchor.FullName, path, out var failure))
                {
                    if (mode == FidelityHardLinks.Require) throw failure!;
                    tally.Kept++;
                    continue;
                }
                // A hard link that does not share its anchor identity would silently keep a separate file.
                if (!FidelityPlatform.TryProbe(anchor.FullName, out var left) || !FidelityPlatform.TryProbe(path, out var right) ||
                    left.Id != right.Id || left.Links < 2 || right.Links < 2)
                    throw new IOException("The hard link inside the copy does not share its anchor identity: " + path);
                tally.Created++;
            }
        }
    }

    // Creates the link beside the member and renames it over the member, so the copy never has a missing entry.
    private static bool TryReplaceWithLink(string anchor, string member, out IOException? failure)
    {
        failure = null;
        string temporary = Path.Combine(Path.GetDirectoryName(member)!, ".fufurefs-link-" + Guid.NewGuid().ToString("N"));
        try { FidelityPlatform.CreateHardLink(anchor, temporary); }
        catch (IOException ex)
        {
            failure = ex;
            return false;
        }
        try
        {
            File.Move(temporary, member, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            failure = ex as IOException ?? new IOException("Cannot replace a copy with a hard link: " + member, ex);
            return false;
        }
    }

    private static FileInfo? RegularCopy(string path)
    {
        var info = new FileInfo(path);
        try
        {
            if (!info.Exists) return null;
            return (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 ? info : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // Applies source directory metadata to the finished copy, deepest directory first and never through a link.
    private static MetadataTally RestoreDirectoryMetadata(string source, string destination, FidelityOptions fidelity,
        bool preserveFileTimestamps, CancellationToken ct)
    {
        bool timestamps = fidelity.PreserveDirectoryTimestamps && preserveFileTimestamps;
        bool modes = fidelity.PreserveDirectoryModes && !OperatingSystem.IsWindows();
        if (!timestamps && !modes) return default;

        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out var relative))
        {
            ct.ThrowIfCancellationRequested();
            directories.Add(relative);
            string path = relative.Length == 0 ? destination : Path.Combine(destination, relative);
            foreach (var entry in FidelityGroups.Enumerate(path))
            {
                ct.ThrowIfCancellationRequested();
                // A cloned junction or symbolic link is not a directory of the copy: touching it would reach outside.
                if (entry.IsDirectory && !entry.Link) pending.Push(relative.Length == 0 ? entry.Name : Path.Combine(relative, entry.Name));
            }
        }
        // Children before parents: writing an entry updates the last-write time of the directory that holds it.
        directories.Sort(static (left, right) => Depth(right).CompareTo(Depth(left)));

        long stamped = 0, restored = 0;
        foreach (string relative in directories)
        {
            ct.ThrowIfCancellationRequested();
            string from = relative.Length == 0 ? source : Path.Combine(source, relative);
            string to = relative.Length == 0 ? destination : Path.Combine(destination, relative);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(from); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) continue;
            if (modes && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(to, File.GetUnixFileMode(from));
                restored++;
            }
            if (timestamps)
            {
                Directory.SetLastWriteTimeUtc(to, Directory.GetLastWriteTimeUtc(from));
                stamped++;
            }
        }
        return new(stamped, restored);
    }

    private static int Depth(string relative) => relative.AsSpan().Count(Path.DirectorySeparatorChar);

    private static void DeleteClonedTree(string destination, int workers)
    {
        if (!OperatingSystem.IsWindows()) MakeTreeWritable(destination);
        DeleteTreeCore(destination, workers, CancellationToken.None);
    }

    // Restored read-only directory modes would block an ordinary delete on Unix. Undo them top-down before
    // reclaiming a failed clone; the original failure stays the one the caller sees.
    private static void MakeTreeWritable(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            try { File.SetUnixFileMode(directory, File.GetUnixFileMode(directory) | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException) { }
            try
            {
                foreach (var entry in FidelityGroups.Enumerate(directory))
                    if (entry.IsDirectory && !entry.Link) pending.Push(Path.Combine(directory, entry.Name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
