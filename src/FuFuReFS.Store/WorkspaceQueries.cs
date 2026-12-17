using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

public sealed partial class LogicalWorkspace
{
    /// <summary>Observe the tree that queries read now: the last committed generation, or the live execution
    /// directory while one is materialized. The manifest is captured once per call and never mixed.</summary>
    public WorkspaceQuerySnapshot Snapshot(CancellationToken ct = default)
    {
        EnsureQueryable();
        ct.ThrowIfCancellationRequested();
        if (ExecutionRoot == null && store.TryPagedSnapshot(Head, Branch, ct) is { } paged) return paged;
        return CaptureSnapshot(CurrentManifest(ct));
    }

    /// <summary>Read up to count bytes at a zero-based absolute offset of one regular file. Fewer bytes are
    /// returned at the end of the file. Links, directories and escaping paths are refused. A logical read pins
    /// one validated store snapshot; it does not revalidate the manifest chain.</summary>
    public WorkspaceByteRange ReadBytes(string path, long offset = 0, int count = 4096, CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ct.ThrowIfCancellationRequested();
        if (ExecutionRoot == null)
        {
            using var paged = store.TryPagedOpenFile(Head, Branch, path, null, null,
                e => count > 0 && offset < e.Length, ct, out var pagedSnapshot, out var pagedEntry);
            if (pagedEntry != null)
            {
                long pagedRemaining = Math.Max(0, pagedEntry.Length - offset);
                int pagedWanted = (int)Math.Min(count, pagedRemaining);
                byte[] pagedData = pagedWanted == 0 ? [] : new byte[pagedWanted];
                int pagedRead = pagedWanted > 0 ? ReadRange(paged!.Stream, offset, pagedData, ct) : 0;
                bool pagedAtEnd = offset + pagedWanted >= pagedEntry.Length || pagedRead < pagedWanted;
                return new(pagedEntry.RelativePath, pagedSnapshot!, offset, pagedEntry.Length,
                    pagedRead == pagedWanted ? pagedData : pagedData[..pagedRead], pagedAtEnd);
            }
        }
        using var reader = QueryReader.Open(this, ct, out var manifest);
        var snapshot = CaptureSnapshot(manifest, reader.Source);
        var entry = RequireFile(manifest, path);
        long remaining = Math.Max(0, entry.Length - offset);
        int wanted = (int)Math.Min(count, remaining);
        byte[] data = wanted == 0 ? [] : new byte[wanted];
        int read = 0;
        if (wanted > 0)
        {
            using var stream = reader.Open(entry);
            read = ReadRange(stream, offset, data, ct);
        }
        bool atEnd = offset + wanted >= entry.Length || read < wanted;
        return new(entry.RelativePath, snapshot, offset, entry.Length, read == wanted ? data : data[..read], atEnd);
    }

    /// <summary>Read decoded lines starting at a one-based line number. Line boundaries match FindText: '\n',
    /// '\r' and "\r\n" end a line and a trailing terminator adds no empty final line. A UTF-8 preamble is
    /// skipped. At least one line is returned unless the file ends; invalid UTF-8 in returned lines throws.
    /// A line longer than maxBytes is returned clipped to that many bytes with Truncated set, so one oversized
    /// line neither buffers without bound nor blocks the following lines.</summary>
    public WorkspaceLinePage ReadLines(string path, int startLine = 1, int maxLines = 200, int maxBytes = 64 << 10,
        CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(startLine);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        string relative = ReFS.CheckedRelative(path);
        return ReadLinesCore(relative, startLine, maxLines, maxBytes, null, null,
            LineParameters(relative, maxLines, maxBytes), ct);
    }

    /// <summary>Continue a paged line read. The cursor must belong to the current observation of the same file
    /// and carries the page limits it was created with.</summary>
    public WorkspaceLinePage ReadLines(WorkspaceLineCursor after, CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentNullException.ThrowIfNull(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(after.NextLine);
        ArgumentOutOfRangeException.ThrowIfNegative(after.NextByteOffset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(after.MaxLines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(after.MaxBytes);
        string relative = ReFS.CheckedRelative(after.Path);
        string parameters = LineParameters(relative, after.MaxLines, after.MaxBytes);
        RequireParameters(parameters, after.Parameters, "line");
        return ReadLinesCore(relative, after.NextLine, after.MaxLines, after.MaxBytes, after.NextByteOffset, after.Snapshot,
            parameters, ct);
    }

    /// <summary>List one page of the immediate children of a directory in ordinal path order. Pass Next back to
    /// read the following page of the same observation.</summary>
    public WorkspaceDirectoryPage ListDirectoryPage(string path = "", int pageSize = 100, WorkspaceDirectoryCursor? after = null,
        CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        string directory = string.IsNullOrEmpty(path) ? "" : ReFS.CheckedRelative(path);
        string parameters = DirectoryParameters(directory, pageSize);
        if (after != null) RequireParameters(parameters, after.Parameters, "directory");
        return ListDirectoryCore(directory, pageSize, after?.After, after?.Snapshot, parameters, ct);
    }

    /// <summary>Continue a paged directory listing with the directory and page size the cursor was created with.</summary>
    public WorkspaceDirectoryPage ListDirectoryPage(WorkspaceDirectoryCursor after, CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentNullException.ThrowIfNull(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(after.PageSize);
        string directory = string.IsNullOrEmpty(after.Directory) ? "" : ReFS.CheckedRelative(after.Directory);
        string parameters = DirectoryParameters(directory, after.PageSize);
        RequireParameters(parameters, after.Parameters, "directory");
        return ListDirectoryCore(directory, after.PageSize, after.After, after.Snapshot, parameters, ct);
    }

    /// <summary>Page through entries selected by multiple include rules minus exclude rules. Every rule and page
    /// size is bound to the returned cursor.</summary>
    public WorkspaceGlobPage GlobPage(WorkspaceGlobRequest request, WorkspaceGlobCursor? after = null, CancellationToken ct = default)
    {
        EnsureQueryable();
        var filter = ValidateGlob(request);
        string parameters = GlobParameters(request);
        if (after != null) RequireParameters(parameters, after.Parameters, "glob");
        return GlobCore(request, filter, after?.After, after?.Snapshot, parameters, ct);
    }

    /// <summary>Continue a paged glob with the rules and page size the cursor was created with.</summary>
    public WorkspaceGlobPage GlobPage(WorkspaceGlobCursor after, CancellationToken ct = default)
    {
        EnsureQueryable();
        ArgumentNullException.ThrowIfNull(after);
        var filter = ValidateGlob(after.Request);
        string parameters = GlobParameters(after.Request);
        RequireParameters(parameters, after.Parameters, "glob");
        return GlobCore(after.Request, filter, after.After, after.Snapshot, parameters, ct);
    }

    private void EnsureQueryable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (busy) throw new InvalidOperationException("Reentrant logical workspace operation.");
    }

    private WorkspaceQuerySnapshot CaptureSnapshot(TreeManifest manifest) =>
        CaptureSnapshot(manifest, ExecutionRoot == null ? WorkspaceQuerySource.Logical : WorkspaceQuerySource.Execution);

    private WorkspaceQuerySnapshot CaptureSnapshot(TreeManifest manifest, WorkspaceQuerySource source) =>
        new(Head, Branch, source, manifest.RootHash, manifest.HashContents);

    /// <summary>One observation for a whole query page. Logical mode pins a single validated store snapshot and
    /// opens every file of the page from it; live mode reads the execution directory. Either way all files of a
    /// page come from the same observation and never mix generations.</summary>
    private readonly struct QueryReader : IDisposable
    {
        private readonly SnapshotStore.QueryReads? pinned;
        private readonly LogicalWorkspace? live;

        private QueryReader(SnapshotStore.QueryReads pinned)
        {
            this.pinned = pinned;
            live = null;
        }

        private QueryReader(LogicalWorkspace live)
        {
            pinned = null;
            this.live = live;
        }

        internal WorkspaceQuerySource Source => pinned != null ? WorkspaceQuerySource.Logical : WorkspaceQuerySource.Execution;

        internal static QueryReader Open(LogicalWorkspace workspace, CancellationToken ct, out TreeManifest manifest)
        {
            if (workspace.ExecutionRoot == null)
            {
                var reads = SnapshotStore.QueryReads.Open(workspace.store, workspace.Head, ct);
                manifest = reads.Tree;
                return new(reads);
            }
            manifest = workspace.CurrentManifest(ct);
            return new(workspace);
        }

        internal Stream Open(TreeEntry entry) =>
            pinned != null ? pinned.Open(entry) : live!.OpenCurrentRead(entry.RelativePath);

        internal byte[] ReadAll(TreeEntry entry, CancellationToken ct) =>
            pinned != null ? pinned.ReadAll(entry, ct) : live!.ReadCurrent(entry, ct);

        public void Dispose() => pinned?.Dispose();
    }

    private static TreeEntry RequireFile(TreeManifest manifest, string path)
    {
        string relative = ReFS.CheckedRelative(path);
        if (manifest.GetEntry(relative) is not { } entry) throw new FileNotFoundException("No such file.", path);
        if (entry.Kind != EntryKind.File)
        {
            if (entry.Kind != EntryKind.Directory) throw new InvalidOperationException("Refusing to follow a link: " + path);
            throw new FileNotFoundException("A regular file was expected.", path);
        }
        // Manifest parents of a valid entry are directories. Verify anyway so a live or damaged tree
        // cannot be read through a link that replaces an ancestor.
        for (string? parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            if (manifest.GetEntry(parent) is not { Kind: EntryKind.Directory })
                throw new InvalidOperationException("Refusing to read through a link: " + path);
        return entry;
    }

    private byte[] ReadCurrent(TreeEntry entry, CancellationToken ct)
    {
        byte[] data = new byte[(int)entry.Length];
        using var stream = OpenCurrentRead(entry.RelativePath);
        int read = 0;
        while (read < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            int count = stream.Read(data, read, data.Length - read);
            if (count == 0) break;
            read += count;
        }
        if (read != data.Length || stream.Length != entry.Length ||
            Convert.ToHexString(SHA256.HashData(data)) != entry.Sha256)
            throw new InvalidDataException("Working file changed during search: " + entry.RelativePath);
        return data;
    }

    private static int ReadRange(Stream stream, long offset, byte[] destination, CancellationToken ct)
    {
        if (stream.CanSeek) stream.Position = offset;
        else Discard(stream, offset, ct);
        int total = 0;
        while (total < destination.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(destination, total, destination.Length - total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static void Discard(Stream stream, long count, CancellationToken ct)
    {
        if (count <= 0) return;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (count > 0)
            {
                ct.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                if (read == 0) return;
                count -= read;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private WorkspaceLinePage ReadLinesCore(string path, int startLine, int maxLines, int maxBytes, long? resumeOffset,
        WorkspaceQuerySnapshot? pinned, string parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ExecutionRoot == null)
        {
            using var paged = store.TryPagedOpenFile(Head, Branch, path, pinned, "line",
                static _ => true, ct, out var pagedSnapshot, out var pagedEntry);
            if (paged != null)
                return ScanLines(paged.Stream, path, pagedEntry!, pagedSnapshot!, startLine, maxLines, maxBytes,
                    resumeOffset, parameters, ct);
        }
        using var reader = QueryReader.Open(this, ct, out var manifest);
        var snapshot = CaptureSnapshot(manifest, reader.Source);
        if (pinned != null) RequireSameSnapshot(pinned, snapshot, "line");
        var entry = RequireFile(manifest, path);
        using var stream = reader.Open(entry);
        return ScanLines(stream, path, entry, snapshot, startLine, maxLines, maxBytes, resumeOffset, parameters, ct);
    }

    private static WorkspaceLinePage ScanLines(Stream stream, string path, TreeEntry entry, WorkspaceQuerySnapshot snapshot,
        int startLine, int maxLines, int maxBytes, long? resumeOffset, string parameters, CancellationToken ct)
    {
        var lines = new List<WorkspaceTextLine>();
        int number = startLine;
        long nextOffset = resumeOffset ?? 0;
        bool endOfStream = false, pending = false, pastEnd = false;
        using (var scanner = new LineScanner(stream, resumeOffset ?? 0, ct))
        {
            if (resumeOffset == null)
            {
                scanner.SkipPreamble();
                // A fresh read skips whole lines without decoding or keeping their bytes.
                for (int skipped = 1; skipped < startLine; skipped++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!scanner.TryReadLine(null, long.MaxValue, out _, out endOfStream)) { pastEnd = true; break; }
                }
            }
            nextOffset = scanner.Position;
            var collected = new ArrayBufferWriter<byte>(256);
            long budget = 0;
            while (!pastEnd && !endOfStream && lines.Count < maxLines)
            {
                ct.ThrowIfCancellationRequested();
                long lineOffset = scanner.Position;
                collected.Clear();
                // A line never collects more than the page budget. The first line is returned clipped; a later
                // line that does not fit stops the page before it.
                long limit = lines.Count == 0 ? maxBytes : maxBytes - budget;
                if (!scanner.TryReadLine(collected, limit, out bool truncated, out endOfStream)) break;
                if (lines.Count > 0 && truncated)
                {
                    nextOffset = lineOffset;
                    pending = true;
                    break;
                }
                string text;
                try
                {
                    text = truncated ? DecodeClipped(collected.WrittenSpan)
                        : SnapshotStore.StrictUtf8.GetString(collected.WrittenSpan);
                }
                catch (DecoderFallbackException e)
                {
                    throw new InvalidDataException($"Line {number} of {entry.RelativePath} is not valid UTF-8.", e);
                }
                lines.Add(new(number, text, truncated));
                budget += collected.WrittenCount;
                number++;
                nextOffset = scanner.Position;
            }
        }
        WorkspaceLineCursor? next = (pending || !endOfStream) && lines.Count > 0
            ? new WorkspaceLineCursor(snapshot, parameters, path, number, nextOffset, maxLines, maxBytes) : null;
        return new(path, snapshot, startLine, lines, next);
    }

    /// <summary>Decode a line clipped at the byte budget. A trailing incomplete sequence is dropped instead of
    /// failing, so a cut inside a multi-byte character is not reported as invalid UTF-8.</summary>
    private static string DecodeClipped(ReadOnlySpan<byte> data)
    {
        var decoder = SnapshotStore.StrictUtf8.GetDecoder();
        Span<char> chars = data.Length <= 512 ? stackalloc char[512] : new char[data.Length];
        int written = decoder.GetChars(data, chars, flush: false);
        return new string(chars[..written]);
    }

    private WorkspaceDirectoryPage ListDirectoryCore(string directory, int pageSize, string? afterPath, WorkspaceQuerySnapshot? pinned,
        string parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ExecutionRoot == null &&
            store.TryPagedListDirectoryPage(Head, Branch, directory, pageSize, afterPath, pinned, parameters, ct, out var paged))
            return paged!;
        var manifest = CurrentManifest(ct);
        var snapshot = CaptureSnapshot(manifest);
        if (pinned != null) RequireSameSnapshot(pinned, snapshot, "directory");
        var children = manifest.ChildrenOf(directory) ?? throw new DirectoryNotFoundException(directory.Length == 0 ? "/" : directory);
        var ordered = children.Values.ToArray();
        Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
        int start = 0;
        if (afterPath != null)
        {
            start = Array.FindIndex(ordered, entry => string.Equals(entry.RelativePath, afterPath, StringComparison.Ordinal)) + 1;
            if (start == 0) throw new InvalidOperationException("The directory cursor no longer names a listed entry: " + afterPath);
        }
        int take = Math.Min(pageSize, ordered.Length - start);
        TreeEntry[] entries = take > 0 ? ordered[start..(start + take)] : [];
        WorkspaceDirectoryCursor? next = start + take < ordered.Length
            ? new WorkspaceDirectoryCursor(snapshot, parameters, directory, pageSize, entries[^1].RelativePath) : null;
        return new(directory, snapshot, entries, ordered.Length, next);
    }

    private static PathSelection ValidateGlob(WorkspaceGlobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Include is null || request.Include.Count == 0) throw new ArgumentException("At least one include rule is required.");
        if (request.Exclude is null) throw new ArgumentException("Exclude must not be null; use an empty list.");
        if (!request.Files && !request.Directories && !request.Links)
            throw new ArgumentException("Enable at least one of Files, Directories or Links.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.PageSize);
        return new PathSelection(request.Include, request.Exclude);
    }

    private WorkspaceGlobPage GlobCore(WorkspaceGlobRequest request, PathSelection filter, string? afterPath,
        WorkspaceQuerySnapshot? pinned, string parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ExecutionRoot == null &&
            store.TryPagedGlobPage(Head, Branch, request, filter, afterPath, pinned, parameters,
                entry => GlobAllows(request, filter, entry), ct, out var paged))
            return paged!;
        var manifest = CurrentManifest(ct);
        var snapshot = CaptureSnapshot(manifest);
        if (pinned != null) RequireSameSnapshot(pinned, snapshot, "glob");
        var entries = new List<TreeEntry>();
        int total = 0;
        bool more = false;
        foreach (var entry in manifest.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!GlobAllows(request, filter, entry)) continue;
            total++;
            if (afterPath != null && string.CompareOrdinal(entry.RelativePath, afterPath) <= 0) continue;
            if (entries.Count < request.PageSize) entries.Add(entry);
            else more = true;
        }
        WorkspaceGlobCursor? next = more
            ? new WorkspaceGlobCursor(snapshot, parameters, request, entries[^1].RelativePath) : null;
        return new(snapshot, entries, total, next);
    }

    private static bool GlobAllows(WorkspaceGlobRequest request, PathSelection filter, TreeEntry entry) => entry.Kind switch
    {
        EntryKind.File => request.Files && filter.Allows(entry.RelativePath, false),
        EntryKind.Directory => request.Directories && filter.Allows(entry.RelativePath, true),
        _ => request.Links && filter.Allows(entry.RelativePath, entry.Kind == EntryKind.DirectoryLink)
    };

    private static void RequireSameSnapshot(WorkspaceQuerySnapshot pinned, WorkspaceQuerySnapshot current, string query)
    {
        if (pinned == current) return;
        throw new InvalidOperationException($"The {query} cursor belongs to another observation: " +
            $"{pinned.Branch} {pinned.Generation} {pinned.Source} {pinned.Stamp} instead of " +
            $"{current.Branch} {current.Generation} {current.Source} {current.Stamp}. Restart the query from its first page.");
    }

    private static void RequireParameters(string expected, string actual, string query)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new ArgumentException($"The {query} cursor was created with different parameters. Restart the query from its first page.");
    }

    private static string DirectoryParameters(string directory, int pageSize) =>
        "directory|" + directory.Length + ":" + directory + "|pageSize=" + pageSize;

    private static string GlobParameters(WorkspaceGlobRequest request) =>
        "glob|files=" + (request.Files ? 1 : 0) + "|directories=" + (request.Directories ? 1 : 0) +
        "|links=" + (request.Links ? 1 : 0) + "|pageSize=" + request.PageSize +
        "|include=" + JoinPatterns(request.Include) + "|exclude=" + JoinPatterns(request.Exclude);

    private static string LineParameters(string path, int maxLines, int maxBytes) =>
        "lines|" + path.Length + ":" + path + "|maxLines=" + maxLines + "|maxBytes=" + maxBytes;

    internal static string JoinPatterns(IReadOnlyList<string> patterns)
    {
        var builder = new StringBuilder();
        foreach (string pattern in patterns) builder.Append(pattern.Length).Append(':').Append(pattern).Append(';');
        return builder.ToString();
    }

    /// <summary>Streams raw UTF-8 lines. Boundaries match MemoryExtensions.EnumerateLines: '\n', '\r' and "\r\n"
    /// terminate a line and a trailing terminator adds no empty final line. UTF-8 continuation bytes never equal
    /// '\r' or '\n', so scanning bytes needs no decoding. The buffer is fixed; collected bytes per line are capped
    /// by the caller's limit and the rest of an oversized line is skipped instead of buffered.</summary>
    private sealed class LineScanner : IDisposable
    {
        private readonly Stream stream;
        private readonly byte[] buffer;
        private int start, end;
        private long bufferOffset;
        private bool exhausted;

        internal LineScanner(Stream stream, long offset, CancellationToken ct)
        {
            this.stream = stream;
            buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            bufferOffset = offset;
            if (offset == 0) return;
            if (stream.CanSeek) stream.Position = offset;
            else Discard(stream, offset, ct);
        }

        internal long Position => bufferOffset + start;

        internal void SkipPreamble()
        {
            if (PeekAt(0) != 0xEF || PeekAt(1) != 0xBB || PeekAt(2) != 0xBF) return;
            start += 3;
        }

        /// <summary>Consume one line, appending at most limit content bytes when collect is given (the terminator
        /// is never appended). A longer line sets truncated after its remainder is skipped. Returns false when the
        /// stream holds no further bytes; ended is then true.</summary>
        internal bool TryReadLine(ArrayBufferWriter<byte>? collect, long limit, out bool truncated, out bool ended)
        {
            truncated = false;
            bool content = false;
            while (true)
            {
                if (start == end && !Refill())
                {
                    ended = true;
                    return content;
                }
                var available = buffer.AsSpan(start, end - start);
                int index = available.IndexOfAny((byte)'\r', (byte)'\n');
                int take = index < 0 ? available.Length : index;
                if (take > 0)
                {
                    if (collect != null && !truncated)
                    {
                        int write = (int)Math.Min(take, Math.Max(0, limit - collect.WrittenCount));
                        if (write > 0) collect.Write(available[..write]);
                        if (write < take) truncated = true;
                    }
                    start += take;
                    content = true;
                }
                if (index < 0) continue;
                int terminator = ReadByte();
                if (terminator == '\r' && PeekByte() == '\n') ReadByte();
                ended = PeekByte() < 0;
                return true;
            }
        }

        private bool Refill()
        {
            if (start > 0)
            {
                int remaining = end - start;
                if (remaining > 0) Buffer.BlockCopy(buffer, start, buffer, 0, remaining);
                bufferOffset += start;
                start = 0;
                end = remaining;
            }
            if (exhausted) return end > start;
            while (end < buffer.Length)
            {
                int read = stream.Read(buffer, end, buffer.Length - end);
                if (read == 0) { exhausted = true; break; }
                end += read;
            }
            return end > start;
        }

        private int PeekByte() => start < end || Refill() ? buffer[start] : -1;

        private int ReadByte() => start < end || Refill() ? buffer[start++] : -1;

        private int PeekAt(int index)
        {
            while (end - start <= index && Refill()) { }
            return start + index < end ? buffer[start + index] : -1;
        }

        public void Dispose() => ArrayPool<byte>.Shared.Return(buffer);
    }
}

public sealed partial class SnapshotStore
{
    /// <summary>One immutable generation pinned for a page of file reads. Opening pins one validated read state
    /// with a single store entry lease and a single snapshot lookup; files are then looked up by exact path in
    /// that state. The lease keeps the generation alive until disposal, so a page never mixes generations.</summary>
    internal sealed class QueryReads : IDisposable
    {
        private readonly SnapshotStore store;
        private readonly FileStream access;
        private readonly ReadState state;
        private bool disposed;

        private QueryReads(SnapshotStore store, FileStream access, ReadState state) =>
            (this.store, this.access, this.state) = (store, access, state);

        /// <summary>Pin the validated read state of one generation: one Enter lease plus ReadSnapshot instead of
        /// one per file.</summary>
        internal static QueryReads Open(SnapshotStore store, GenerationId id, CancellationToken ct)
        {
            var access = store.Enter(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                store.EnsureAvailable(id);
                return new(store, access, store.ReadSnapshot(id, ct));
            }
            catch
            {
                access.Dispose();
                throw;
            }
        }

        internal TreeManifest Tree => state.Tree;

        // Share the transaction reader's no-follow open, length and immutable-attribute checks.
        // Checking a FileStream handle after an ordinary open would only inspect a link's target.
        internal FileStream Open(TreeEntry entry) => store.OpenOwner(Require(entry));

        /// <summary>Read one complete regular file of the pinned snapshot and verify its stored length and, when
        /// the manifest carries one, its SHA-256 digest.</summary>
        internal byte[] ReadAll(TreeEntry entry, CancellationToken ct)
        {
            var item = Require(entry);
            byte[] data = new byte[checked((int)item.Entry.Length)];
            using (var stream = store.OpenOwner(item))
            {
                ct.ThrowIfCancellationRequested();
                stream.ReadExactly(data);
            }
            if (ReFS.IsDigest(item.Entry.Sha256) &&
                !string.Equals(Convert.ToHexString(SHA256.HashData(data)), item.Entry.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Stored payload digest mismatch: " + entry.RelativePath);
            return data;
        }

        private Item Require(TreeEntry entry)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (state.Items.Get(entry.RelativePath) is not { Owner: not null } item || item.Entry.Kind != EntryKind.File ||
                item.Entry != entry)
                throw new InvalidOperationException("The file is not part of this snapshot: " + entry.RelativePath);
            return item;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            access.Dispose();
        }
    }
}
