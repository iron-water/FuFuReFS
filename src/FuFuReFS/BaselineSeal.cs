using System.Text.Json;

namespace FuFuReFS;

public static partial class ReFS
{
    private sealed record SealItem(string RelativePath, Guid? FileId, UnixFileMode? Mode);
    private sealed record SealState(int Version, string Root, Guid? RootId, List<SealItem> Writable);

    /// <summary>Marks regular files read-only as accident prevention. Keep the recovery file outside the tree.</summary>
    public static void SealDirectory(string directory, string sealFile, CancellationToken cancellationToken = default)
    {
        var (root, statePath) = SealPaths(directory, sealFile);
        Guid? id = OperatingSystem.IsWindows() ? Native.FileIdentity(root) : null;
        var state = new SealState(1, root, id, []);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(root));
        while (pending.TryPop(out var parent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in parent.EnumerateFileSystemInfos("*", AllEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (entry is DirectoryInfo child) pending.Push(child);
                else if (!entry.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    state.Writable.Add(new(CheckedRelative(Path.GetRelativePath(root, entry.FullName)),
                        OperatingSystem.IsWindows() ? Native.FileIdentity(entry.FullName) : null,
                        OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(entry.FullName)));
                }
            }
        }
        // Record the old state first. Unseal is idempotent after interruption, even halfway through a seal.
        AtomicFiles.Write(statePath, stream => JsonSerializer.Serialize(stream, state), overwrite: false);
        try
        {
            foreach (var item in state.Writable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = CheckedSealItem(root, item);
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            }
        }
        catch
        {
            try { UnsealDirectory(root, statePath); } catch { /* Retain recovery state if rollback also fails. */ }
            throw;
        }
    }

    /// <summary>Restores only the writable files recorded by SealDirectory. Supply a trusted recovery file.</summary>
    public static void UnsealDirectory(string directory, string sealFile, CancellationToken cancellationToken = default)
    {
        var (root, statePath) = SealPaths(directory, sealFile);
        NoLinks(statePath);
        SealState? state;
        using (var stream = File.OpenRead(statePath)) state = JsonSerializer.Deserialize<SealState>(stream);
        if (state is not { Version: 1, Writable: not null } || !PathComparer.Equals(root, state.Root) ||
            OperatingSystem.IsWindows() && state.RootId != Native.FileIdentity(root))
            throw new InvalidDataException("Seal does not belong to this tree.");
        foreach (var item in state.Writable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = CheckedSealItem(root, item);
            if (!OperatingSystem.IsWindows() && item.Mode is { } mode) File.SetUnixFileMode(path, mode);
            else File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
        File.Delete(statePath);
    }

    private static (string Root, string StatePath) SealPaths(string directory, string sealFile)
    {
        string root = Full(directory), path = Full(sealFile);
        NoLinks(root);
        ValidateNonOverlapping(root, path);
        NoLinks(Path.GetDirectoryName(path)!);
        return (root, path);
    }

    private static string CheckedSealItem(string root, SealItem item)
    {
        string path = Path.Combine(root, CheckedRelative(item.RelativePath));
        NoLinks(path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.Directory) ||
            OperatingSystem.IsWindows() && item.FileId != Native.FileIdentity(path))
            throw new IOException("Sealed entry was replaced: " + path);
        return path;
    }
}
