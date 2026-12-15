using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Disposable, like rotation and lock state. A reader takes one snapshot on its first eligible
    // capture. Concurrent stores may replace one another's hints without changing any generation.
    // Only a verified physical payload can become an Owner in a published v2 manifest.
    private bool loadedHints;
    private string SmallHintsPath => PathIn("locks", "small-owners.bin");
    private const int HintBytes = 16 << 20, HintHeader = 4 + 32, HintRecord = 32 + 16 + 2;
    private static readonly UTF8Encoding HintEncoding = new(false, true);
    private static ReadOnlySpan<byte> HintMagic => "FSH\x01"u8;

    // Both methods run under the instance catalog lock and the shared store lease. Bound the file
    // before allocating and validate all names before they can reach an open. Never follow a link.
    private void LoadSmallHints(CancellationToken ct)
    {
        using var meter = Measure(StorePhase.LoadSmallHints);
        try
        {
            string path = SmallHintsPath;
            if (!File.Exists(path)) return;
            ReFS.NoLinks(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < HintHeader or > HintBytes) return;
            byte[] buffer = new byte[(int)stream.Length];
            stream.ReadExactly(buffer);
            ReadOnlySpan<byte> body = buffer.AsSpan(HintHeader);
            if (!buffer.AsSpan(0, 4).SequenceEqual(HintMagic) ||
                !SHA256.HashData(body).AsSpan().SequenceEqual(buffer.AsSpan(4, 32))) return;
            while (!body.IsEmpty && smallOwners.Count < Options.SharedSmallFileEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (body.Length < HintRecord) throw new InvalidDataException();
                int length = BinaryPrimitives.ReadUInt16LittleEndian(body[48..]);
                if (length == 0 || length > body.Length - HintRecord) throw new InvalidDataException();
                string name = HintEncoding.GetString(body.Slice(HintRecord, length));
                if (ReFS.CheckedRelative(name) != name) throw new InvalidDataException();
                var id = new GenerationId(new Guid(body.Slice(32, 16)).ToString("N"));
                AdmitSmall(Convert.ToHexString(body[..32]), new(id, name));
                body = body[(HintRecord + length)..];
            }
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e) || e is ArgumentException)
        {
            smallOrder.Clear();
            smallOwners.Clear();
        }
        finally { loadedHints = true; }
    }

    private void SaveSmallHints(CancellationToken ct)
    {
        using var meter = Measure(StorePhase.SaveSmallHints);
        try
        {
            ReFS.NoLinks(Path.Combine(Root, "locks"));
            using var body = new MemoryStream();
            Span<byte> header = stackalloc byte[HintRecord];
            foreach (var hash in smallOrder)
            {
                ct.ThrowIfCancellationRequested();
                var owner = smallOwners[hash];
                int bytes = HintEncoding.GetByteCount(owner.Name);
                if (bytes > ushort.MaxValue) continue;
                if (HintHeader + body.Length + HintRecord + bytes > HintBytes) break;
                Convert.FromHexString(hash).CopyTo(header);
                Guid.ParseExact(owner.Id.Key, "N").TryWriteBytes(header[32..]);
                BinaryPrimitives.WriteUInt16LittleEndian(header[48..], (ushort)bytes);
                body.Write(header);
                body.Write(HintEncoding.GetBytes(owner.Name));
            }
            AtomicFiles.Write(SmallHintsPath, file =>
            {
                ct.ThrowIfCancellationRequested();
                var bytes = body.GetBuffer().AsSpan(0, checked((int)body.Length));
                file.Write(HintMagic);
                file.Write(SHA256.HashData(bytes));
                file.Write(bytes);
            });
        }
        catch (Exception e) when (ReFS.JournalUnavailable(e) || e is ArgumentException)
        {
            if (meter != null) meter.FallbackReason = "Could not persist small-file hints.";
        }
    }
}
