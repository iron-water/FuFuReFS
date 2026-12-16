using System.Buffers;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class ChangeSet
{
    /// <summary>Read from the current position to EOF now, without taking ownership or requiring a seekable
    /// stream. Uses bounded memory and a private delete-on-close spool until commit or disposal.</summary>
    public void WriteStream(string path, Stream input, CancellationToken ct = default) => Freeze(Kind.Write, path, input, ct);

    /// <summary>Append to an existing file in the ordered batch view. Uses the same input contract as WriteStream.</summary>
    public void AppendStream(string path, Stream input, CancellationToken ct = default) => Freeze(Kind.Append, path, input, ct);

    /// <summary>Replace every non-overlapping ordinal occurrence in strict UTF-8 text. Requires at least one match.</summary>
    public void EditAll(string path, string oldText, string newText, int maxBytes = 4 << 20)
    {
        ArgumentException.ThrowIfNullOrEmpty(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (oldText.Contains('\0') || newText.Contains('\0')) throw new ArgumentException("NUL in text edit.");
        Add(new(Kind.EditAll, path, oldText, SnapshotStore.StrictUtf8.GetBytes(newText), MaxBytes: maxBytes));
    }

    /// <summary>Replace 1-based inclusive lines in strict UTF-8 text, including their line terminators. CR,
    /// LF and CRLF are recognized. The replacement supplies its own terminators. A leading BOM is preserved.</summary>
    public void ReplaceLines(string path, int startLine, int endLine, string text, int maxBytes = 4 << 20)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(startLine, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(endLine, startLine);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (text.Contains('\0')) throw new ArgumentException("NUL in text edit.");
        Add(new(Kind.ReplaceLines, path, Bytes: SnapshotStore.StrictUtf8.GetBytes(text), Offset: startLine,
            RemoveLength: endLine, MaxBytes: maxBytes));
    }

    internal sealed record FrozenInput(FileStream File, long Length, string Digest)
    {
        // A copied recipe and its edited sibling may run on different workers. Never share a mutable position.
        internal void Read(long offset, Span<byte> target)
        {
            while (!target.IsEmpty)
            {
                int n = RandomAccess.Read(File.SafeFileHandle, target, offset);
                if (n == 0) throw new EndOfStreamException("Truncated transaction input.");
                offset += n;
                target = target[n..];
            }
        }
    }

    private void Freeze(Kind kind, string path, Stream input, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(operations == null, this);
        ArgumentNullException.ThrowIfNull(input);
        path = SnapshotStore.ChangePath(path);
        ct.ThrowIfCancellationRequested();
        ReFS.NoLinks(Path.Combine(store.Root, "locks"));
        string temp = store.PathIn("locks", $".input-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
            System.IO.FileOptions.DeleteOnClose);
        try
        {
            string sha = CopyInput(input, file, store.Options.MaxLogicalBytes, ct);
            long length = file.Position;
            file.Flush();
            file.Position = 0;
            if (ReFS.HashFile(file, ct, out long read) != sha || read != length)
                throw new InvalidDataException("Transaction input spool mismatch.");
            Add(new(kind, path, Input: new(file, length, sha)));
        }
        catch { file.Dispose(); throw; }
    }

    internal static string CopyInput(Stream input, FileStream output, long limit, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 << 10);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, buffer.Length);
                if (n == 0) break;
                if (n > limit - output.Position) throw new NotSupportedException("Stream exceeds the store byte limit.");
                hash.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
            }
            ct.ThrowIfCancellationRequested();
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
