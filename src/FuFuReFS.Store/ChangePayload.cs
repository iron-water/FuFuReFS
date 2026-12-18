using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Literal slices refer to private queue buffers. Source slices are always disjoint and ordered,
    // so even a batch of splices needs just one sequential pass over the original immutable bytes.
    private readonly record struct Piece(long Offset, long Length, byte[]? Literal, ChangeSet.FrozenInput? Input = null);
    private sealed class FileRecipe(Item? source, List<Piece> pieces)
    {
        internal Item? Source => source;
        internal IReadOnlyList<Piece> Pieces => pieces;
        internal string? LiteralDigest { get; private init; }
        internal static FileRecipe Create(Piece content, string? digest) =>
            new(null, [content]) { LiteralDigest = digest };
        internal static FileRecipe FromOwner(Item item) => new(item, [new(0, item.Entry.Length, null)]);

        internal FileRecipe Splice(long start, long remove, Piece insert, CancellationToken ct)
        {
            var result = new List<Piece>();
            long position = 0, end = start + remove;
            bool inserted = false;
            foreach (var piece in pieces)
            {
                ct.ThrowIfCancellationRequested();
                long next = position + piece.Length;
                if (position < start)
                    result.Add(piece with { Length = Math.Min(start, next) - position });
                if (!inserted && next >= start)
                {
                    if (insert.Length > 0) result.Add(insert);
                    inserted = true;
                }
                if (next > end)
                {
                    long skip = Math.Max(0, end - position);
                    result.Add(piece with { Offset = piece.Offset + skip, Length = piece.Length - skip });
                }
                position = next;
            }
            if (!inserted && insert.Length != 0) result.Add(insert);
            return new(source, result);
        }
    }

    private ChangeSet.Operation TextSplice(FileRecipe recipe, int length, ChangeSet.Operation op, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            using var input = recipe.Source == null ? null : OpenOwner(recipe.Source);
            var bytes = buffer.AsSpan(0, length);
            int at = 0;
            foreach (var piece in recipe.Pieces)
            {
                ct.ThrowIfCancellationRequested();
                var segment = bytes.Slice(at, checked((int)piece.Length));
                if (piece.Literal != null) piece.Literal.AsSpan((int)piece.Offset, segment.Length).CopyTo(segment);
                else if (piece.Input != null) piece.Input.Read(piece.Offset, segment);
                else
                {
                    input!.Position = piece.Offset;
                    input.ReadExactly(segment);
                }
                at += segment.Length;
            }
            if (at != length || bytes.Contains((byte)0)) throw new InvalidDataException("Expected UTF-8 text.");
            _ = StrictUtf8.GetCharCount(bytes);
            if (op.Kind == ChangeSet.Kind.ReplaceLines)
            {
                int pos = bytes.StartsWith("\uFEFF"u8) ? 3 : 0, start = pos;
                for (int line = 1; pos < bytes.Length; line++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (line == op.Offset) start = pos;
                    int end = bytes[pos..].IndexOfAny((byte)'\r', (byte)'\n');
                    pos = end < 0 ? length : pos + end + 1;
                    if (pos < length && bytes[pos - 1] == '\r' && bytes[pos] == '\n') pos++;
                    if (line == op.RemoveLength) return op with { Offset = start, RemoveLength = pos - start };
                }
                throw new ArgumentOutOfRangeException(nameof(op), "Line range outside file.");
            }
            var needle = StrictUtf8.GetBytes(op.Target!);
            int offset = bytes.IndexOf(needle);
            if (offset < 0) throw new InvalidDataException("Text edit requires a match.");
            if (op.Kind == ChangeSet.Kind.EditAll) return ReplaceMatches(bytes, needle, op, ct);
            if (bytes[(offset + 1)..].IndexOf(needle) >= 0)
                throw new InvalidDataException("Text edit requires exactly one match.");
            return op with { Offset = offset, RemoveLength = needle.Length };
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static ChangeSet.Operation ReplaceMatches(ReadOnlySpan<byte> bytes, byte[] needle, ChangeSet.Operation op, CancellationToken ct)
    {
        // Bound expansion before allocating, even for a one-byte needle and a very large replacement.
        long size = bytes.Length;
        var remaining = bytes;
        while (remaining.IndexOf(needle) is int match && match >= 0)
        {
            ct.ThrowIfCancellationRequested();
            size += op.Bytes!.Length - needle.Length;
            if (size > op.MaxBytes) throw new NotSupportedException("Expanded text exceeds maxBytes.");
            remaining = remaining[(match + needle.Length)..];
        }
        byte[] result = new byte[(int)size];
        var output = result.AsSpan();
        remaining = bytes;
        while (remaining.IndexOf(needle) is int match && match >= 0)
        {
            ct.ThrowIfCancellationRequested();
            remaining[..match].CopyTo(output);
            op.Bytes!.CopyTo(output[match..]);
            output = output[(match + op.Bytes!.Length)..];
            remaining = remaining[(match + needle.Length)..];
        }
        remaining.CopyTo(output);
        return op with { Offset = 0, RemoveLength = bytes.Length, Bytes = result };
    }

    private FileStream OpenOwner(Item item)
    {
        if (OperatingSystem.IsWindows())
        {
            var handle = Native.OpenStoreFile(Native.LongPath(Source(item)), create: false, out var flags);
            try
            {
                if (!flags.HasFlag(FileAttributes.ReadOnly) || Native.GetFileSize(handle) != item.Entry.Length)
                    throw new InvalidDataException("Mutable or truncated stored payload: " + item.Path);
                return new(handle, FileAccess.Read, 1);
            }
            catch { handle.Dispose(); throw; }
        }
        var input = ReadContent(item);
        try
        {
            if (!File.GetAttributes(input.SafeFileHandle).HasFlag(FileAttributes.ReadOnly))
                throw new InvalidDataException("Mutable stored payload: " + item.Path);
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private void VerifyOwner(Item item, FileMeter? meter, CancellationToken ct)
    {
        using var input = OpenOwner(item);
        long start = meter == null ? 0 : Stopwatch.GetTimestamp();
        long n = item.Entry.Length;
        string sha = OperatingSystem.IsWindows() && n < SmallHashLimit
            ? ReFS.HashSmallPayload(input.SafeFileHandle, (int)n, ct)
            : ReFS.HashFile(input, ct, out n, HashBufferSize(item.Entry.Length));
        meter?.Hashed(start, n);
        if (sha != item.Entry.Sha256 || n != item.Entry.Length)
            throw new InvalidDataException("Damaged copy source: " + item.Path);
    }

    private Item WriteRecipe(string stage, Item item, FileRecipe recipe, FileMeter? meter, CancellationToken ct)
    {
        long writeStart = meter == null ? 0 : Stopwatch.GetTimestamp();
        long priorHash = meter?.HashTicks ?? 0;
        string dest = Path.Combine(stage, "files", ReFS.CheckedRelative(item.Path));
        // Windows small pure-literal fast path matching Revisions.CopyAndHash: direct CreateNewWrite handle,
        // full readback SHA-256 verification on the exclusive handle, and single FileBasicInfo seal.
        // Publication durability relies on WriteManifest Flush(true), atomic Directory.Move, and head Flush(true).
        if (OperatingSystem.IsWindows() && recipe.Source == null && recipe.Pieces.Count == 1 &&
            recipe.Pieces[0] is { Literal: { } fastLiteral, Offset: 0 } fastPiece &&
            fastPiece.Length == item.Entry.Length && item.Entry.Length < SmallHashLimit)
        {
            int len = (int)fastPiece.Length;
            string expectedFast = recipe.LiteralDigest ?? Convert.ToHexString(SHA256.HashData(fastLiteral.AsSpan(0, len)));
            using var handle = Native.CreateNewWrite(Native.LongPath(dest), readBack: true);
            if (len > 0) Native.WriteSequential(handle, fastLiteral, len);
            meter?.Copied(writeStart, new(1, 0, 0, 0, len, 0));
            long hashStart = meter == null ? 0 : Stopwatch.GetTimestamp();
            if (len > 0) Native.SeekBegin(handle, 0);
            string actualFast = ReFS.HashSmallPayload(handle, len, ct);
            meter?.Hashed(hashStart, len);
            if (actualFast != expectedFast) throw new InvalidDataException("Staged payload mismatch: " + item.Path);
            var fastTime = new DateTime(item.Entry.LastWriteUtcTicks, DateTimeKind.Utc);
            Native.SetLastWriteTime(handle, fastTime.ToFileTimeUtc(), FileAttributes.Archive | FileAttributes.ReadOnly);
            return item with { Entry = item.Entry with { Sha256 = actualFast } };
        }
        using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1);
        if (recipe.Source != null && item.Entry.Length >= 8L * 1024 * 1024)
            return WriteLargeSplice(stage, output, item, recipe, writeStart, meter, ct);
        string? literalDigest = recipe.LiteralDigest;
        if (literalDigest == null && recipe.Source == null && recipe.Pieces.Count == 1 &&
            recipe.Pieces[0] is { Literal: { } wholeLiteral } wholePiece)
            literalDigest = Convert.ToHexString(SHA256.HashData(wholeLiteral.AsSpan((int)wholePiece.Offset, (int)wholePiece.Length)));
        using var resultHash = literalDigest == null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var original = recipe.Source == null ? null : OpenOwner(recipe.Source);
        using var originalHash = original == null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        bool canRangeClone = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
        uint cluster = original == null || !canRangeClone ? 0 : ReFS.ClusterForTree(Root, stage, Options.CloneOptions.Mode);
        if (cluster != 0 && item.Entry.Length >= cluster)
        {
            if (OperatingSystem.IsWindows() && recipe.Source!.Attributes.HasFlag(FileAttributes.SparseFile))
                Native.TrySetSparse(output.SafeFileHandle);
            output.SetLength(item.Entry.Length);
        }
        long cloned = 0;
        int fallbacks = 0;
        var buffer = original == null ? null : ArrayPool<byte>.Shared.Rent(HashBufferSize(original.Length));
        try
        {
            foreach (var piece in recipe.Pieces)
            {
                ct.ThrowIfCancellationRequested();
                if (piece.Literal != null)
                {
                    var remaining = piece.Literal.AsSpan((int)piece.Offset, (int)piece.Length);
                    while (!remaining.IsEmpty)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = Math.Min(remaining.Length, 1 << 20);
                        resultHash?.AppendData(remaining[..n]);
                        output.Write(remaining[..n]);
                        remaining = remaining[n..];
                    }
                    continue;
                }
                if (piece.Input != null)
                {
                    buffer ??= ArrayPool<byte>.Shared.Rent(128 << 10);
                    for (long at = 0; at < piece.Length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var chunk = buffer.AsSpan(0, (int)Math.Min(buffer.Length, piece.Length - at));
                        piece.Input.Read(piece.Offset + at, chunk);
                        resultHash?.AppendData(chunk);
                        output.Write(chunk);
                        at += chunk.Length;
                    }
                    continue;
                }
                // Consume skipped bytes too: a splice must not silently legitimize a damaged source.
                Consume(piece.Offset - original!.Position, keep: false, copy: false);
                long remainingBytes = piece.Length;
                if (cluster != 0 && remainingBytes >= Math.Max((long)cluster, Options.CloneOptions.SmallFileBytes) &&
                    original.Position % cluster == output.Position % cluster)
                {
                    long leading = (cluster - original.Position % cluster) % cluster;
                    Consume(leading, keep: true, copy: true);
                    remainingBytes -= leading;
                    long aligned = remainingBytes - remainingBytes % cluster;
                    if (aligned > 0)
                    {
                        output.Flush();
                        if (!TryCloneSpliceRange(original.SafeFileHandle, output.SafeFileHandle,
                                original.Position, output.Position, aligned, item.Entry.Length,
                                allowIntegritySync: cloned == 0 && output.Position == 0,
                                recipe.Source!.Path, dest, ref fallbacks, ct))
                        {
                            // Overwrite the whole attempted span, including any successfully mapped prefix.
                            aligned = 0;
                        }
                        Consume(aligned, keep: true, copy: false);
                        output.Position += aligned;
                        cloned += aligned;
                        remainingBytes -= aligned;
                    }
                }
                Consume(remainingBytes, keep: true, copy: true);
            }
            if (original != null)
            {
                Consume(recipe.Source!.Entry.Length - original.Position, keep: false, copy: false);
                if (original.Length != recipe.Source.Entry.Length ||
                    Convert.ToHexString(originalHash!.GetHashAndReset()) != recipe.Source.Entry.Sha256)
                    throw new InvalidDataException("Damaged splice source: " + recipe.Source.Path);
            }
        }
        finally { if (buffer != null) ArrayPool<byte>.Shared.Return(buffer); }

        string expected = literalDigest ?? Convert.ToHexString(resultHash!.GetHashAndReset());
        if (output.Position != item.Entry.Length) throw new InvalidDataException("Invalid splice length.");
        output.Flush(false);
        // The input hash is interleaved with staging. Charge this interval only once.
        meter?.Copied(writeStart + (meter.HashTicks - priorHash), new(1, 0, 0, cloned, item.Entry.Length - cloned, fallbacks));
        long start = meter == null ? 0 : Stopwatch.GetTimestamp();
        long bytes = item.Entry.Length;
        string actual;
        if (OperatingSystem.IsWindows() && bytes < SmallHashLimit)
        {
            Native.SeekBegin(output.SafeFileHandle, 0);
            actual = ReFS.HashSmallPayload(output.SafeFileHandle, (int)bytes, ct);
        }
        else
        {
            output.Position = 0;
            actual = ReFS.HashFile(output, ct, out bytes, HashBufferSize(item.Entry.Length));
        }
        meter?.Hashed(start, bytes);
        if (actual != expected || bytes != item.Entry.Length) throw new InvalidDataException("Staged payload mismatch: " + item.Path);
        var time = new DateTime(item.Entry.LastWriteUtcTicks, DateTimeKind.Utc);
        var flags = (File.GetAttributes(output.SafeFileHandle) & ~FileAttributes.Normal) | FileAttributes.ReadOnly;
        if (OperatingSystem.IsWindows()) Native.SetLastWriteTime(output.SafeFileHandle, time.ToFileTimeUtc(), flags);
        else
        {
            File.SetLastWriteTimeUtc(output.SafeFileHandle, time);
            File.SetAttributes(output.SafeFileHandle, flags);
        }
        return item with { Entry = item.Entry with { Sha256 = actual } };

        void Consume(long count, bool keep, bool copy)
        {
            if (count < 0) throw new InvalidDataException("Out-of-order source ranges.");
            while (count != 0)
            {
                ct.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, (int)Math.Min(buffer!.Length, count));
                long hashStart = meter == null ? 0 : Stopwatch.GetTimestamp();
                original!.ReadExactly(block);
                originalHash!.AppendData(block);
                meter?.Hashed(hashStart, block.Length);
                if (keep) resultHash!.AppendData(block);
                if (copy) output.Write(block);
                count -= block.Length;
            }
        }
    }

    // Large splices (>= 8 MiB): stage output via block clones + small writes first, then overlap all three
    // independent SHA-256 passes (immutable source integrity, logical expected digest, exclusive output readback).
    private Item WriteLargeSplice(string stage, FileStream output, Item item, FileRecipe recipe,
        long writeStart, FileMeter? meter, CancellationToken ct)
    {
        var source = recipe.Source!;
        using var original = OpenOwner(source);
        if (original.Length != source.Entry.Length)
            throw new InvalidDataException("Damaged splice source: " + source.Path);
        uint cluster = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
            ? ReFS.ClusterForTree(Root, stage, Options.CloneOptions.Mode) : 0;
        if (cluster != 0 && item.Entry.Length >= cluster)
        {
            if (OperatingSystem.IsWindows() && source.Attributes.HasFlag(FileAttributes.SparseFile))
                Native.TrySetSparse(output.SafeFileHandle);
            output.SetLength(item.Entry.Length);
        }
        long cloned = 0, srcCursor = 0;
        int fallbacks = 0;
        int bufBytes = HashBufferSize(Math.Max(original.Length, item.Entry.Length));
        var buffer = ArrayPool<byte>.Shared.Rent(bufBytes);
        try
        {
            foreach (var piece in recipe.Pieces)
            {
                ct.ThrowIfCancellationRequested();
                if (piece.Literal != null)
                {
                    var remaining = piece.Literal.AsSpan((int)piece.Offset, (int)piece.Length);
                    while (!remaining.IsEmpty)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = Math.Min(remaining.Length, 1 << 20);
                        output.Write(remaining[..n]);
                        remaining = remaining[n..];
                    }
                    continue;
                }
                if (piece.Input != null)
                {
                    for (long at = 0; at < piece.Length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var chunk = buffer.AsSpan(0, (int)Math.Min(buffer.Length, piece.Length - at));
                        piece.Input.Read(piece.Offset + at, chunk);
                        output.Write(chunk);
                        at += chunk.Length;
                    }
                    continue;
                }
                if (piece.Offset < srcCursor) throw new InvalidDataException("Out-of-order source ranges.");
                if (piece.Offset > source.Entry.Length - piece.Length)
                    throw new InvalidDataException("Damaged splice source: " + source.Path);
                original.Position = piece.Offset;
                long remainingBytes = piece.Length;
                if (cluster != 0 && remainingBytes >= Math.Max((long)cluster, Options.CloneOptions.SmallFileBytes) &&
                    original.Position % cluster == output.Position % cluster)
                {
                    long leading = (cluster - original.Position % cluster) % cluster;
                    CopyBytes(original, output, buffer, leading, ct);
                    remainingBytes -= leading;
                    long aligned = remainingBytes - remainingBytes % cluster;
                    if (aligned > 0)
                    {
                        output.Flush();
                        if (!TryCloneSpliceRange(original.SafeFileHandle, output.SafeFileHandle,
                                original.Position, output.Position, aligned, item.Entry.Length,
                                allowIntegritySync: cloned == 0 && output.Position == 0,
                                source.Path, item.Path, ref fallbacks, ct))
                        {
                            aligned = 0;
                        }
                        original.Position += aligned;
                        output.Position += aligned;
                        cloned += aligned;
                        remainingBytes -= aligned;
                    }
                }
                CopyBytes(original, output, buffer, remainingBytes, ct);
                srcCursor = piece.Offset + piece.Length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }

        if (output.Position != item.Entry.Length) throw new InvalidDataException("Invalid splice length.");
        output.Flush(false);
        meter?.Copied(writeStart, new(1, 0, 0, cloned, item.Entry.Length - cloned, fallbacks));

        long verifyStart = meter == null ? 0 : Stopwatch.GetTimestamp();
        string? expected = null, actual = null;
        long origRead = 0, actualBytes = 0;
        try
        {
            Parallel.Invoke(new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
                () =>
                {
                    original.Position = 0;
                    string origSha = ReFS.HashFile(original, ct, out origRead, HashBufferSize(original.Length));
                    if (origRead != source.Entry.Length || origSha != source.Entry.Sha256)
                        throw new InvalidDataException("Damaged splice source: " + source.Path);
                },
                () => expected = ComputeRecipeDigest(source, recipe.Pieces, bufBytes, ct),
                () =>
                {
                    output.Position = 0;
                    actual = ReFS.HashFile(output, ct, out actualBytes, HashBufferSize(item.Entry.Length));
                });
        }
        catch (AggregateException error)
        {
            var flat = error.Flatten();
            if (flat.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException) is { } cancelled)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cancelled);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(flat.InnerExceptions[0]);
        }
        meter?.Hashed(verifyStart, origRead + actualBytes);
        if (actual != expected || actualBytes != item.Entry.Length)
            throw new InvalidDataException("Staged payload mismatch: " + item.Path);
        var time = new DateTime(item.Entry.LastWriteUtcTicks, DateTimeKind.Utc);
        var flags = (File.GetAttributes(output.SafeFileHandle) & ~FileAttributes.Normal) | FileAttributes.ReadOnly;
        if (OperatingSystem.IsWindows()) Native.SetLastWriteTime(output.SafeFileHandle, time.ToFileTimeUtc(), flags);
        else
        {
            File.SetLastWriteTimeUtc(output.SafeFileHandle, time);
            File.SetAttributes(output.SafeFileHandle, flags);
        }
        return item with { Entry = item.Entry with { Sha256 = actual } };
    }

    private bool TryCloneSpliceRange(Microsoft.Win32.SafeHandles.SafeFileHandle source,
        Microsoft.Win32.SafeHandles.SafeFileHandle destination, long sourceOffset, long destinationOffset,
        long aligned, long totalOutputLength, bool allowIntegritySync, string sourceName, string destName,
        ref int fallbacks, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                Native.CloneRanges(source, destination, aligned, ct, sourceOffset, destinationOffset,
                    atomicSource: Options.CloneOptions.AtomicSourceClone,
                    flushSource: Options.CloneOptions.FlushSourceBeforeClone);
                return true;
            }
            catch (Win32Exception e) when (allowIntegritySync && e.NativeErrorCode is 50 or 87 &&
                                           Native.TrySyncIntegrityInformation(source, destination))
            {
                Native.SetEndOfFile(destination, totalOutputLength);
                try
                {
                    Native.CloneRanges(source, destination, aligned, ct, sourceOffset, destinationOffset,
                        atomicSource: Options.CloneOptions.AtomicSourceClone,
                        flushSource: Options.CloneOptions.FlushSourceBeforeClone);
                    return true;
                }
                catch (Win32Exception retry) when (Options.CloneOptions.Mode == CloneMode.Auto && retry.NativeErrorCode is 1 or 17 or 50 or 87 or 347)
                {
                    if (retry.NativeErrorCode == 347) fallbacks++;
                    return false;
                }
            }
            catch (Win32Exception e) when (Options.CloneOptions.Mode == CloneMode.Auto && e.NativeErrorCode is 1 or 17 or 50 or 87 or 347)
            {
                if (e.NativeErrorCode == 347) fallbacks++;
                return false;
            }
        }
        if (OperatingSystem.IsLinux())
        {
            if (Native.TryCloneRangeLinux(source, destination, sourceOffset, destinationOffset, aligned, out int errno))
                return true;
            if (Options.CloneOptions.Mode == CloneMode.Auto && ReFS.IsLinuxCloneFallback(errno))
                return false;
            throw ReFS.CloneFailure(errno, sourceName, destName, linux: true);
        }
        return false;
    }

    private static void CopyBytes(FileStream input, FileStream output, byte[] buffer, long count, CancellationToken ct)
    {
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var block = buffer.AsSpan(0, (int)Math.Min(buffer.Length, count));
            input.ReadExactly(block);
            output.Write(block);
            count -= block.Length;
        }
    }

    private string ComputeRecipeDigest(Item source, IReadOnlyList<Piece> pieces, int bufBytes, CancellationToken ct)
    {
        using var input = OpenOwner(source);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var current = ArrayPool<byte>.Shared.Rent(bufBytes);
        var next = ArrayPool<byte>.Shared.Rent(bufBytes);
        Task<int>? pending = null;
        try
        {
            foreach (var piece in pieces)
            {
                ct.ThrowIfCancellationRequested();
                if (piece.Literal != null)
                {
                    hash.AppendData(piece.Literal, (int)piece.Offset, (int)piece.Length);
                    continue;
                }
                if (piece.Input != null)
                {
                    for (long at = 0; at < piece.Length;)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(bufBytes, piece.Length - at);
                        piece.Input.Read(piece.Offset + at, current.AsSpan(0, n));
                        hash.AppendData(current, 0, n);
                        at += n;
                    }
                    continue;
                }
                input.Position = piece.Offset;
                long remaining = piece.Length;
                if (remaining >= 8L * 1024 * 1024 && bufBytes >= 512 * 1024)
                {
                    int first = (int)Math.Min(bufBytes, remaining);
                    input.ReadExactly(current.AsSpan(0, first));
                    remaining -= first;
                    int n = first;
                    while (n > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int nextLen = (int)Math.Min(bufBytes, remaining);
                        if (nextLen > 0)
                        {
                            var target = next;
                            pending = Task.Run(() => { input.ReadExactly(target.AsSpan(0, nextLen)); return nextLen; });
                        }
                        hash.AppendData(current, 0, n);
                        if (pending != null)
                        {
                            n = pending.GetAwaiter().GetResult();
                            pending = null;
                            remaining -= n;
                            (current, next) = (next, current);
                        }
                        else n = 0;
                    }
                }
                else
                {
                    while (remaining > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(bufBytes, remaining);
                        input.ReadExactly(current.AsSpan(0, n));
                        hash.AppendData(current, 0, n);
                        remaining -= n;
                    }
                }
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            if (pending != null) { try { pending.GetAwaiter().GetResult(); } catch { } }
            ArrayPool<byte>.Shared.Return(current);
            ArrayPool<byte>.Shared.Return(next);
        }
    }
}
