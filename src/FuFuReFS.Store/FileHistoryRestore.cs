namespace FuFuReFS.Store;

/// <summary>Bounds for restoring one stored file version into a branch head.</summary>
public sealed record FileRestoreOptions
{
    /// <summary>Optional admission bound. Restoration streams verification and reuses the immutable payload.</summary>
    public long MaxBytes { get; init; } = long.MaxValue;
    /// <summary>Create ancestor directories that are missing at the current head in the same change set.
    /// Default true. False lets the change set fail when a parent directory is absent.</summary>
    public bool CreateMissingDirectories { get; init; } = true;
}

/// <summary>Outcome of a single-file restore. <see cref="Published"/> is false when the expected head was
/// stale: nothing was written and no implicit rebase happened. <see cref="Changed"/> is true only when this
/// call moved the head to a new generation.</summary>
public sealed record FileRestoreResult(bool Published, GenerationId Head, bool Changed);

public sealed partial class SnapshotStore
{
    /// <summary>Restore one regular file (or its absence) from a stored generation into a branch head.
    /// The change is one <see cref="ChangeSet"/> against the exact expected head, so a head that moved in the
    /// meantime returns Published=false instead of overwriting anyone. Restore the historical timestamp, mode,
    /// portable attributes and verified immutable content without duplicating a potentially large payload.</summary>
    /// <exception cref="InvalidOperationException">The head has no retained data, the selected content was
    /// reclaimed, or the head holds a non-file at the path or an ancestor.</exception>
    /// <exception cref="NotSupportedException">The selected version is not a regular file or exceeds
    /// <see cref="FileRestoreOptions.MaxBytes"/>.</exception>
    public FileRestoreResult RestoreFile(string branch, GenerationId expectedHead, string path, GenerationId from,
        FileRestoreOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        _ = expectedHead.Key;
        _ = from.Key;
        options ??= new();
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        string relative = ChangePath(path);
        using var access = Enter(ct);
        var observed = Head(branch);
        if (observed != expectedHead) return new(false, observed, false);
        EnsureAvailable(expectedHead);
        EnsureAvailable(from);
        Item? target;
        try { target = ReadSnapshot(from, ct).Items.Get(relative); }
        catch (DirectoryNotFoundException e) { throw new FileNotFoundException("Source generation not found: " + from, relative, e); }
        var head = ReadSnapshot(expectedHead, ct);
        var current = head.Items.Get(relative);
        var actions = new List<ChangeSet.Operation>();
        if (target is { Entry.Kind: not EntryKind.File })
            throw new NotSupportedException("Only regular files can be restored: " + relative);
        if (current is { Entry.Kind: not EntryKind.File })
            throw new InvalidOperationException("Destination is not a regular file: " + relative);
        if (target == null)
        {
            if (current != null) actions.Add(new(ChangeSet.Kind.Delete, relative));
        }
        else
        {
            if (target.Entry.Length > options.MaxBytes) throw new NotSupportedException("Restore byte limit: " + relative);
            if (!VersionAvailable(from, target, ct))
                throw new InvalidOperationException("The selected content is no longer retained: " + relative);
            if (options.CreateMissingDirectories)
            {
                for (int slash = relative.IndexOf(Path.DirectorySeparatorChar); slash > 0;
                     slash = relative.IndexOf(Path.DirectorySeparatorChar, slash + 1))
                {
                    string ancestor = relative[..slash];
                    var item = head.Items.Get(ancestor);
                    if (item is { Entry.Kind: EntryKind.Directory }) continue;
                    if (item != null) throw new InvalidOperationException("Expected a directory: " + ancestor);
                    actions.Add(new(ChangeSet.Kind.CreateDirectory, ancestor));
                }
            }
            actions.Add(new(ChangeSet.Kind.Write, relative, Restore: target));
        }
        var commit = CommitAgainst(branch, observed, head, actions, ct);
        return new(commit.Published, commit.Head, commit.Published && commit.Head != expectedHead);
    }

    /// <summary>Open the payload bytes of one stored file version, resolved through the entry's owner.
    /// Like <see cref="OpenRead"/>, reject expired generations even when a retained snapshot references
    /// the same bytes. The returned stream is not re-hashed while streaming.</summary>
    /// <exception cref="FileNotFoundException">The manifest or a regular file version is absent.</exception>
    /// <exception cref="InvalidOperationException">The payload file is no longer present in the store.</exception>
    public Stream OpenFileVersion(GenerationId generation, string path)
    {
        _ = generation.Key;
        string relative = ReFS.CheckedRelative(path);
        using var access = Enter();
        var state = ReadSnapshot(generation, default);
        if (state.Items.Get(relative) is not { Entry.Kind: EntryKind.File } item)
            throw new FileNotFoundException("No regular file version at this path.", relative);
        if (!VersionAvailable(generation, item, default))
            throw new InvalidOperationException($"The content of generation {generation} at {relative} is no longer retained.");
        string source = Source(item);
        ReFS.NoLinks(source);
        return new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    /// <summary>True when <see cref="OpenFileVersion"/> would succeed for this path and generation.</summary>
    public bool CanReadVersion(GenerationId generation, string path)
    {
        _ = generation.Key;
        string relative = ReFS.CheckedRelative(path);
        using var access = Enter();
        try
        {
            return ReadSnapshot(generation, default).Items.Get(relative) is { Entry.Kind: EntryKind.File } item && VersionAvailable(generation, item, default);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
