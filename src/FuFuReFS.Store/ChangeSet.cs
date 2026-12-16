namespace FuFuReFS.Store;

/// <summary>One ordered, optimistic batch against an immutable branch head. No directory, lock or GC pin
/// is held while editing. Operations are checked in sequence at Commit. Dispose abandons an unused batch.</summary>
public sealed partial class ChangeSet : IDisposable
{
    internal enum Kind { Write, ReplaceRange, Append, EditText, EditAll, ReplaceLines, CreateDirectory, Move, Copy, Delete, Require }
    internal sealed record Operation(Kind Kind, string Path, string? Target = null, byte[]? Bytes = null,
        long Offset = 0, long RemoveLength = 0, bool Recursive = false, int MaxBytes = 0, bool Overwrite = false,
        FrozenInput? Input = null, Item? Restore = null);
    private readonly SnapshotStore store;
    private readonly string branch;
    private readonly LogicalWorkspace? session;
    private List<Operation>? operations = [];
    public GenerationId ExpectedHead { get; }
    private CommitMetadata? metadata;

    /// <summary>Optional audit metadata recorded in the manifest of the generation this batch publishes:
    /// caller, message, origin and correlation id. Validated strictly when set and never truncated;
    /// assigning null clears it. A batch that publishes nothing records nothing.</summary>
    public CommitMetadata? Metadata
    {
        get => metadata;
        set => metadata = value?.Validated();
    }

    internal ChangeSet(SnapshotStore store, string branch, GenerationId expectedHead, LogicalWorkspace? session = null)
    {
        this.store = store;
        this.branch = branch;
        this.session = session;
        ExpectedHead = expectedHead;
    }

    // Single writer. Snapshot caller buffers, not the caller's mutable arrays or streams.
    private void Add(Operation operation) => (operations ?? throw new ObjectDisposedException(nameof(ChangeSet))).Add(operation);

    /// <summary>Create or overwrite a regular file. The parent must already exist in the batch view.
    /// Writing identical bytes to an unchanged stored file revalidates and preserves its existing timestamp.</summary>
    public void Write(string path, ReadOnlySpan<byte> content) => Add(new(Kind.Write, path, Bytes: content.ToArray()));

    /// <summary>Splice bytes at a zero-based offset in the current batch view. A zero removal inserts;
    /// an empty replacement deletes. Neither the start nor the end may be beyond the current file.</summary>
    public void ReplaceRange(string path, long offset, long removeLength, ReadOnlySpan<byte> replacement) =>
        Add(new(Kind.ReplaceRange, path, Bytes: replacement.ToArray(), Offset: offset, RemoveLength: removeLength));

    /// <summary>Replace one unambiguous, ordinal UTF-8 match in the current batch view. Refuse binary,
    /// invalid UTF-8 or oversized input. Use ReplaceRange for large files or known byte offsets.</summary>
    public void EditText(string path, string oldText, string newText, int maxBytes = 4 << 20)
    {
        ArgumentException.ThrowIfNullOrEmpty(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (oldText.Contains('\0') || newText.Contains('\0')) throw new ArgumentException("NUL in text edit.");
        Add(new(Kind.EditText, path, oldText, SnapshotStore.StrictUtf8.GetBytes(newText), MaxBytes: maxBytes));
    }

    public void CreateDirectory(string path) => Add(new(Kind.CreateDirectory, path));
    /// <summary>Move a regular file or a tracked, link-free subtree to an absent name.</summary>
    public void Move(string from, string to) => Add(new(Kind.Move, from, to));
    /// <summary>Copy a file or subtree by immutable owner reference; materialization still creates independent files.</summary>
    public void Copy(string from, string to) => Copy(from, to, false);
    /// <summary>Explicit overwrite applies only to a regular file copied onto another regular file.</summary>
    public void Copy(string from, string to, bool overwrite) => Add(new(Kind.Copy, from, to, Overwrite: overwrite));
    public void Delete(string path, bool recursive = false) => Add(new(Kind.Delete, path, Recursive: recursive));

    /// <summary>Consume this batch, even on failure. A stale head returns Published=false and never rebases implicitly.</summary>
    public PublishResult Commit(CancellationToken ct = default) => Finish(false, ct);

    /// <summary>Include an additional read dependency, including absence or the contents of a tracked directory.</summary>
    public void RequireUnchanged(string path) => Add(new(Kind.Require, SnapshotStore.ChangePath(path)));

    /// <summary>Allow unrelated changes while guarding all sources, destinations, parent directories and read
    /// dependencies against the original generation. Concurrent races can still return Published=false.</summary>
    public PublishResult CommitIfUnchanged(CancellationToken ct = default) => Finish(true, ct);

    private PublishResult Finish(bool guarded, CancellationToken ct)
    {
        var pending = Interlocked.Exchange(ref operations, null) ?? throw new ObjectDisposedException(nameof(ChangeSet));
        try
        {
            return session == null ? store.CommitChanges(branch, ExpectedHead, pending, ct, guarded, metadata)
                : session.Commit(ExpectedHead, pending, ct, guarded, metadata);
        }
        finally { Release(pending); }
    }

    private static void Release(List<Operation>? pending)
    {
        if (pending != null) foreach (var op in pending) op.Input?.File.Dispose();
    }

    public void Dispose() => Release(Interlocked.Exchange(ref operations, null));
}

public sealed partial class SnapshotStore
{
    /// <summary>Queue changes without forking. Only tracked regular files and directories are mutable.</summary>
    public ChangeSet BeginChanges(string branch, GenerationId expectedHead)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        _ = expectedHead.Key;
        return new(this, branch, expectedHead);
    }
}
