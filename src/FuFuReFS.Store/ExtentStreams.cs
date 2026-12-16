using System.Security.Cryptography;

namespace FuFuReFS.Store;

/// <summary>Read-only wrapper that hashes every byte pulled from the inner stream. A whole-file SHA-256 is thus
/// produced while the content is chunked, instead of being assembled from per-extent digests. The inner stream
/// stays owned by the caller.</summary>
internal sealed class ExtentHashReader(Stream inner) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    /// <summary>Bytes pulled from the inner stream so far; the stored extents must cover exactly this many bytes.</summary>
    internal long Consumed { get; private set; }

    internal string Finish() => Convert.ToHexString(hash.GetHashAndReset());

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = inner.Read(buffer, offset, count);
        if (read > 0) { hash.AppendData(buffer, offset, read); Consumed += read; }
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        int read = inner.Read(buffer);
        if (read > 0) { hash.AppendData(buffer[..read]); Consumed += read; }
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Write-only wrapper that hashes bytes on their way to the destination, so a streamed read-back yields
/// the whole-file SHA-256 of exactly the bytes it emitted. The destination stays owned by the caller.</summary>
internal sealed class ExtentHashWriter(Stream inner) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    internal string Finish() => Convert.ToHexString(hash.GetHashAndReset());

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override void Write(byte[] buffer, int offset, int count)
    {
        hash.AppendData(buffer, offset, count);
        inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        hash.AppendData(buffer);
        inner.Write(buffer);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Read-only limit over an inner stream that ends after a fixed number of bytes, so one extent can be
/// chunked on its own. A lookahead byte belonging to this extent is delivered first, which lets the producer probe
/// whether more content follows without consuming a byte twice.</summary>
internal sealed class ExtentLimitStream(Stream inner, long limit, byte lookahead) : Stream
{
    private bool pending = true;
    private long delivered;

    /// <summary>True once the limit was reached, so the inner stream may still hold bytes for the next extent.</summary>
    internal bool LimitReached { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (count == 0) return 0;
        int written = 0;
        if (pending)
        {
            buffer[offset] = lookahead;
            pending = false;
            delivered = written = 1;
        }
        long room = limit - delivered;
        if (room > 0 && count > written)
        {
            int read = inner.Read(buffer, offset + written, (int)Math.Min(count - written, room));
            written += read;
            delivered += read;
        }
        if (delivered >= limit) LimitReached = true;
        return written;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Read-only concatenation of the retained head fragment, the caller's replacement stream and the
/// retained tail fragment. Only the new bytes and the chunks broken by the cut are chunked, as one extent run.</summary>
internal sealed class ExtentConcatStream(ReadOnlyMemory<byte> head, Stream middle, ReadOnlyMemory<byte> tail) : Stream
{
    private int stage;
    private int headAt;
    private int tailAt;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        int written = 0;
        while (written < count)
        {
            if (stage == 0)
            {
                int take = Math.Min(count - written, head.Length - headAt);
                if (take > 0)
                {
                    head.Span.Slice(headAt, take).CopyTo(buffer.AsSpan(offset + written));
                    headAt += take;
                    written += take;
                }
                if (headAt < head.Length) break;
                stage = 1;
            }
            else if (stage == 1)
            {
                int read = middle.Read(buffer, offset + written, count - written);
                if (read > 0) { written += read; continue; }
                stage = 2;
            }
            else if (stage == 2)
            {
                int take = Math.Min(count - written, tail.Length - tailAt);
                if (take > 0)
                {
                    tail.Span.Slice(tailAt, take).CopyTo(buffer.AsSpan(offset + written));
                    tailAt += take;
                    written += take;
                }
                if (tailAt < tail.Length) break;
                stage = 3;
            }
            else break;
        }
        return written;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
