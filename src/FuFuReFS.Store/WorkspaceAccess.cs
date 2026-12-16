namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    internal static string ChangePath(string raw)
    {
        string path = ReFS.CheckedRelative(raw);
        _ = StrictUtf8.GetByteCount(path);
        if (OperatingSystem.IsWindows())
            foreach (var part in path.Split(Path.DirectorySeparatorChar))
                if (part.Length > 255 || SharedDependencies.IsDeviceName(part))
                    throw new ArgumentException("Expected a valid Windows file name: " + part, nameof(raw));
        return path;
    }

    internal TreeManifest CurrentTree(GenerationId id, CancellationToken ct)
    {
        using var access = Enter(ct);
        EnsureAvailable(id);
        return ReadSnapshot(id, ct).Tree;
    }

    // Use the same policy-aware scanner, identity checks, hash reuse and journal fallback as Checkpoint.
    // Do not advance the cursor or install the private delta in the workspace's mutable index.
    internal TreeManifest LiveTree(string root, Revision previous, DirectoryIndex index, CancellationToken ct)
    {
        var delta = Scan(root, previous, index, ct);
        if (delta.Removed.Count == 0 && delta.Updates.Count == 0) return index.Tree();
        var replaced = delta.Removed;
        foreach (var item in delta.Updates) replaced.Add(item.Path);
        return new(index.Items.Values.Where(i => !replaced.Contains(i.Path)).Concat(delta.Updates)
            .Select(i => i.Entry).ToArray(), true, deferTreeHash: true);
    }
}

public sealed partial class Workspace
{
    /// <summary>Inspect the quiescent working tree without publishing or consuming the journal cursor.</summary>
    public TreeManifest CurrentManifest(CancellationToken ct = default)
    {
        lock (Gate)
        {
            CheckOpen(ct);
            using var access = Store.Enter(ct);
            EnsureIndex();
            var tree = Store.LiveTree(Root, revision!, index!, ct);
            CheckOpen(ct);
            return tree;
        }
    }

    private string ResolveFile(string raw, bool writing, out FileAttributes? flags)
    {
        string relative = SnapshotStore.ChangePath(raw);
        var policy = Store.PolicyOf(relative);
        if (policy == EntryPolicy.Exclude || writing && policy != EntryPolicy.Track)
            throw new IOException("Path not allowed by the workspace policy: " + raw);
        string path = Path.Combine(Root, relative);
        ReFS.NoLinks(Path.GetDirectoryName(path)!);
        // A case-sensitive policy cannot be bypassed via alternate casing or a Windows short name.
        if (OperatingSystem.IsWindows() && Store.Options.Policy != null)
        {
            string parent = Root;
            foreach (string part in relative.Split(Path.DirectorySeparatorChar))
            {
                string? actual = Directory.EnumerateFileSystemEntries(parent, part).FirstOrDefault();
                if (actual != null && Path.GetFileName(actual) != part) throw new IOException("Use exact names: " + raw);
                parent = Path.Combine(parent, part);
            }
        }
        try { flags = File.GetAttributes(path); }
        catch (FileNotFoundException) when (writing) { flags = null; return path; }
        if ((flags.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            writing && flags.Value.HasFlag(FileAttributes.ReadOnly)) throw new IOException("Not a suitable regular file: " + raw);
        return path;
    }

    /// <summary>Read a regular working file. Close the stream before resuming external writers or retiring the workspace.</summary>
    public Stream OpenCurrentRead(string path)
    {
        lock (Gate)
        {
            CheckOpen();
            return File.OpenRead(ResolveFile(path, false, out _));
        }
    }

    /// <summary>Replace one tracked working file by sibling rename. Writers must be stopped. No checkpoint is created.</summary>
    public void WriteCurrent(string path, Stream input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        lock (Gate)
        {
            CheckOpen(ct);
            string target = ResolveFile(path, true, out var flags);
            var identity = flags == null ? null : SnapshotStore.Identity(target);
            string temp = Path.Combine(Path.GetDirectoryName(target)!, $".write-{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    created = true;
                    string digest = ChangeSet.CopyInput(input, output, Store.Options.MaxLogicalBytes, ct);
                    long length = output.Position;
                    output.Flush(true);
                    output.Position = 0;
                    if (ReFS.HashFile(output, ct, out long read) != digest || read != length)
                        throw new InvalidDataException("Staged file changed: " + path);
                    if (flags != null)
                    {
                        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(output.SafeFileHandle, File.GetUnixFileMode(target));
                        else File.SetAttributes(output.SafeFileHandle, flags.Value & (FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.System));
                    }
                }
                CheckOpen(ct);
                if (ResolveFile(path, true, out var current) != target || current != flags ||
                    flags != null && SnapshotStore.Identity(target) != identity) throw new IOException("Working file changed: " + path);
                ct.ThrowIfCancellationRequested();
                File.Move(temp, target, flags != null);
                created = false;
            }
            finally { if (created) File.Delete(temp); }
        }
    }
}

public sealed partial class LogicalWorkspace
{
    /// <summary>Read the observed generation or, after materialization, the quiescent working tree including local edits.</summary>
    public TreeManifest CurrentManifest(CancellationToken ct = default)
    {
        Check(execution != null);
        busy = true;
        try { return execution?.CurrentManifest(ct) ?? store.CurrentTree(Head, ct); }
        finally { busy = false; }
    }

    public Stream OpenCurrentRead(string path)
    {
        Check(execution != null);
        busy = true;
        try { return execution?.OpenCurrentRead(path) ?? store.OpenRead(Head, SnapshotStore.ChangePath(path)); }
        finally { busy = false; }
    }

    /// <summary>Before materialization, publish a single strict CAS transaction. Afterwards, atomically update
    /// one working file, leaving publication to PublishExecution. The caller owns the input stream.</summary>
    public void WriteCurrent(string path, Stream input, CancellationToken ct = default)
    {
        Check(execution != null);
        busy = true;
        try
        {
            if (execution != null) { execution.WriteCurrent(path, input, ct); return; }
            using var changes = store.BeginChanges(Branch, Head);
            changes.WriteStream(path, input, ct);
            var result = changes.Commit(ct);
            if (!result.Published) throw new WorkspacePublishConflictException(Head, result.Head);
            Head = result.Head;
        }
        finally { busy = false; }
    }

    /// <summary>After stopping writers, checkpoint and return to logical mode only on successful publication.
    /// Conflicts keep the live lease. A cleanup error after CAS is reported separately, never as a failed publish.</summary>
    public PublishResult PublishAndRelease(CancellationToken ct = default)
    {
        var result = PublishExecution(ct);
        if (!result.Published || result.WorkspaceUpdateError != null) return result;
        try { DiscardExecution(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return result with { WorkspaceUpdateError = e.Message }; }
        return result;
    }
}
