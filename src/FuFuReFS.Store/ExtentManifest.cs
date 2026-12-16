using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

/// <summary>One immutable extent of a file: a contiguous chunk slice of a stored content-defined recipe. Replacements
/// trim extents into such slices and reuse the rest, so retained bytes are never re-chunked and no digest is
/// assembled from other digests. Recipe identifies the immutable recipe that owns the chunks; FirstChunk and
/// ChunkCount select the slice.</summary>
public sealed record ExtentSpan(string Recipe, int FirstChunk, int ChunkCount, long Length, string MerkleRoot);

/// <summary>Content-addressed immutable list of the extents that reproduce one file. ManifestId is the SHA-256 of
/// the canonical manifest bytes, so every span is authenticated before an extent is read. Sha256 is the ordinary
/// whole-file SHA-256, verified whenever the content is streamed back.</summary>
public sealed record ExtentManifest(string ManifestId, string Sha256, long Length, IReadOnlyList<ExtentSpan> Spans);

/// <summary>Canonical binary encoding of extent manifests: a fixed header followed by one fixed-size record for
/// each span. The identifier is the SHA-256 of the whole encoding, so decoding rejects any changed byte.</summary>
internal static class ExtentManifestCodec
{
    private const int HeaderBytes = 8 + 4 + 8 + 32;
    private const int SpanBytes = 32 + 4 + 4 + 8 + 32;
    private static ReadOnlySpan<byte> Magic => "FuFuExt1"u8;

    internal static byte[] Encode(string sha256, long length, IReadOnlyList<ExtentSpan> spans, out string manifestId)
    {
        if (!ReFS.IsDigest(sha256)) throw new InvalidDataException("Invalid file digest.");
        if (length < 0 || (long)spans.Count * SpanBytes > int.MaxValue - HeaderBytes)
            throw new InvalidDataException("Invalid extent manifest.");
        byte[] bytes = new byte[HeaderBytes + spans.Count * SpanBytes];
        var buffer = bytes.AsSpan();
        Magic.CopyTo(buffer);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[8..], spans.Count);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[12..], length);
        Convert.FromHexString(sha256).CopyTo(buffer[20..]);
        long total = 0;
        int at = HeaderBytes;
        foreach (var span in spans)
        {
            Validate(span);
            total = checked(total + span.Length);
            Convert.FromHexString(span.Recipe).CopyTo(buffer[at..]);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[(at + 32)..], span.FirstChunk);
            BinaryPrimitives.WriteInt32LittleEndian(buffer[(at + 36)..], span.ChunkCount);
            BinaryPrimitives.WriteInt64LittleEndian(buffer[(at + 40)..], span.Length);
            Convert.FromHexString(span.MerkleRoot).CopyTo(buffer[(at + 48)..]);
            at += SpanBytes;
        }
        if (total != length) throw new InvalidDataException("Invalid extent manifest length.");
        manifestId = Convert.ToHexString(SHA256.HashData(bytes));
        return bytes;
    }

    internal static ExtentManifest Decode(byte[] bytes, string manifestId)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!ReFS.IsDigest(manifestId)) throw new InvalidDataException("Invalid manifest name.");
        if (Convert.ToHexString(SHA256.HashData(bytes)) != manifestId)
            throw new InvalidDataException("Damaged extent manifest: " + manifestId);
        if (bytes.Length < HeaderBytes || !bytes.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid extent manifest: " + manifestId);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        long length = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(12));
        if (count < 0 || length < 0 || (long)bytes.Length != HeaderBytes + (long)count * SpanBytes)
            throw new InvalidDataException("Invalid extent manifest: " + manifestId);
        string sha256 = Convert.ToHexString(bytes, 20, 32);
        var spans = new ExtentSpan[count];
        long total = 0;
        for (int i = 0; i < count; i++)
        {
            int at = HeaderBytes + i * SpanBytes;
            var span = new ExtentSpan(
                Convert.ToHexString(bytes, at, 32),
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 32)),
                BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 36)),
                BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 40)),
                Convert.ToHexString(bytes, at + 48, 32));
            Validate(span);
            total = checked(total + span.Length);
            spans[i] = span;
        }
        if (total != length || !ReFS.IsDigest(sha256)) throw new InvalidDataException("Invalid extent manifest: " + manifestId);
        return new ExtentManifest(manifestId, sha256, length, Array.AsReadOnly(spans));
    }

    // A slice holds whole recipe chunks: every chunk is at most the chunk maximum and all but the recipe's last
    // chunk are at least the minimum, so the same bounds hold for a slice as for a stored recipe.
    private static void Validate(ExtentSpan span)
    {
        if (!ReFS.IsDigest(span.Recipe) || !ReFS.IsDigest(span.MerkleRoot))
            throw new InvalidDataException("Invalid extent identifiers.");
        if (span.FirstChunk < 0 || span.ChunkCount <= 0 || span.FirstChunk > int.MaxValue - span.ChunkCount)
            throw new InvalidDataException("Invalid extent slice.");
        if (span.Length <= 0 || span.Length > (long)span.ChunkCount * ChunkStore.MaxChunk ||
            span.Length <= (long)(span.ChunkCount - 1) * ChunkStore.MinChunk)
            throw new InvalidDataException("Invalid extent length.");
    }
}
