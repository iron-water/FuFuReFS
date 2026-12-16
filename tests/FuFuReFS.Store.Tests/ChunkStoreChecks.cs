using System.Security.Cryptography;
using FuFuReFS.Store;

internal static class ChunkStoreChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Chunk store: " + label);
        Console.WriteLine("PASS chunk store: " + label);
    }
    private static void Throws(Action action, string label)
    {
        try { action(); }
        catch (Exception) { Console.WriteLine("PASS chunk store: " + label); return; }
        throw new InvalidOperationException("Chunk store: " + label);
    }
    private static byte[] Bytes(int count, uint x)
    {
        var data = new byte[count];
        for (int i = 0; i < count; i++) { x ^= x << 13; x ^= x >> 17; x ^= x << 5; data[i] = (byte)x; }
        return data;
    }
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string Flip(string hex) => (hex[0] == '0' ? '1' : '0') + hex[1..];
    private static byte[] Read(ChunkStore store, ChunkReceipt receipt)
    {
        using var output = new MemoryStream();
        store.CopyTo(receipt, output);
        if (output.Length != receipt.Length) throw new InvalidOperationException("Chunk store: copied length differs from receipt");
        return output.ToArray();
    }

    private sealed class ShortStream(byte[] data, int limit) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, limit), data.Length - position);
            Buffer.BlockCopy(data, position, buffer, offset, take);
            position += take;
            return take;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static void Run(string root)
    {
        Directory.CreateDirectory(root);
        string storeRoot = Path.Combine(root, "main");
        var store = new ChunkStore(storeRoot);
        Check(!typeof(IDisposable).IsAssignableFrom(store.GetType()), "not disposable");
        var empty = store.Put(new MemoryStream());
        Check(empty.Length == 0 && empty.NewBytes == 0 && empty.Sha256 == Digest(Array.Empty<byte>()) &&
            !string.IsNullOrEmpty(empty.MerkleRoot) && Read(store, empty).Length == 0, "empty file");
        var again = store.Put(new MemoryStream(Array.Empty<byte>()), CancellationToken.None);
        Check(again.NewBytes == 0 && again.Sha256 == empty.Sha256 && again.MerkleRoot == empty.MerkleRoot, "empty repeat");

        byte[] v1 = Bytes(4 << 20, 0xC0FFEE);
        var r1 = store.Put(new MemoryStream(v1));
        Check(r1.Length == v1.Length && r1.Sha256 == Digest(v1) && r1.Sha256.Length == 64 &&
            r1.Sha256.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'F')) && r1.NewBytes == v1.Length &&
            r1.ChunkCount > 1 && r1.MerkleRoot is { Length: > 0 } && r1.MerkleRoot != empty.MerkleRoot, "fresh put sha, new bytes, chunks");
        Check(Read(store, r1).AsSpan().SequenceEqual(v1), "copy 4 MiB payload");

        byte[] v2 = (byte[])v1.Clone();
        for (int i = v2.Length / 2; i < v2.Length / 2 + 64; i++) v2[i] ^= 0xA5;
        var r2 = store.Put(new MemoryStream(v2));
        Check(r2.Length == v2.Length && r2.Sha256 == Digest(v2) && r2.MerkleRoot != r1.MerkleRoot &&
            r2.NewBytes > 0 && r2.NewBytes < v1.Length / 2 && Read(store, r2).AsSpan().SequenceEqual(v2), "local change reuses chunks");

        byte[] v3 = [0x5A, .. v1];
        var r3 = store.Put(new MemoryStream(v3));
        Check(r3.Length == v3.Length && r3.Sha256 == Digest(v3) && r3.MerkleRoot != r1.MerkleRoot &&
            r3.NewBytes > 0 && r3.NewBytes < v1.Length / 2 && Read(store, r3).AsSpan().SequenceEqual(v3), "prefixed byte reuses chunks");

        var streamed = store.Put(new ShortStream(v2, 257));
        Check(streamed.Length == r2.Length && streamed.Sha256 == r2.Sha256 && streamed.MerkleRoot == r2.MerkleRoot &&
            streamed.ChunkCount == r2.ChunkCount && streamed.NewBytes == 0, "short non-seekable reads");

        var reopened = new ChunkStore(storeRoot);
        var replayed = reopened.Put(new MemoryStream(v2));
        Check(replayed.NewBytes == 0 && replayed.MerkleRoot == r2.MerkleRoot && Read(reopened, empty).Length == 0 &&
            Read(reopened, r2).AsSpan().SequenceEqual(v2) && Read(reopened, r3).AsSpan().SequenceEqual(v3), "reopened store reuses and copies");

        Throws(() => store.CopyTo(r2 with { MerkleRoot = Flip(r2.MerkleRoot) }, new MemoryStream()), "forged Merkle root rejected");
        Throws(() => store.CopyTo(r2 with { Length = r2.Length + 1 }, new MemoryStream()), "forged length rejected");
        Throws(() => store.CopyTo(r2 with { Sha256 = Flip(r2.Sha256) }, new MemoryStream()), "forged digest rejected");

        Throws(() => store.Collect([r2 with { MerkleRoot = Flip(r2.MerkleRoot) }]), "gc rejects invalid root");
        Check(Read(store, r1).AsSpan().SequenceEqual(v1) && Read(store, r2).AsSpan().SequenceEqual(v2), "rejected gc deletes nothing");
        store.Collect([r2]);
        Check(Read(store, r2).AsSpan().SequenceEqual(v2), "gc retains kept version");
        Throws(() => Read(store, r1), "gc drops released chunks");

        string tamperRoot = Path.Combine(root, "tamper");
        var tamperStore = new ChunkStore(tamperRoot);
        byte[] payload = Bytes(150_000, 4242);
        var receipt = tamperStore.Put(new MemoryStream(payload));
        var repeated = tamperStore.Put(new MemoryStream(payload));
        Check(repeated.NewBytes == 0 && repeated.Sha256 == receipt.Sha256 && repeated.MerkleRoot == receipt.MerkleRoot, "repeated put reuses objects");
        int tampered = 0;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(tamperRoot, "chunks"), "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length == 0) continue;
            int first = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(first ^ 0xFF));
            tampered++;
        }
        Check(tampered > 0, "tamper setup found objects");
        var tamperCheck = new ChunkStore(tamperRoot);
        Throws(() => Read(tamperCheck, receipt), "tampered chunk read rejected");
        Throws(() => tamperCheck.Put(new MemoryStream(payload)), "repeated put rejects tampered object");
    }
}
