using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Compact binary codec for disposable page index roots (FFPG\x03), prefix-compressed leaves (FFPL\x03)
    // and optional directory-hash sidecars (FFPD\x03). Every field is strictly bounds-checked; any truncation,
    // trailing garbage, invalid UTF-8 or malformed digest throws InvalidDataException so callers fall back to v2.
    private static class PagedIndexBinary
    {
        internal static ReadOnlySpan<byte> RootMagic => "FFPG\x03"u8;
        internal static ReadOnlySpan<byte> LeafMagic => "FFPL\x03"u8;
        internal static ReadOnlySpan<byte> DirsMagic => "FFPD\x03"u8;

        internal static bool IsBinaryRoot(ReadOnlySpan<byte> body) => body.Length >= 5 && body[..5].SequenceEqual(RootMagic);
        internal static bool IsBinaryLeaf(ReadOnlySpan<byte> body) => body.Length >= 5 && body[..5].SequenceEqual(LeafMagic);

        internal static byte[] EncodeRoot(PageRoot root)
        {
            var writer = new BufferWriter(Math.Max(256, root.Pages.Length * 64 + root.Proof.Length * 48 + 128));
            writer.WriteBytes(RootMagic);
            writer.WriteInt64(root.Count);
            byte metaFlags = 0;
            if (root.TreeHash != null) metaFlags |= 1;
            if (root.DirsDigest != null) metaFlags |= 2;
            if (root.FileCount.HasValue) metaFlags |= 4;
            if (root.LogicalBytes.HasValue) metaFlags |= 8;
            if (root.Depth.HasValue) metaFlags |= 16;
            if (root.PolicyVersion != null) metaFlags |= 32;
            writer.WriteByte(metaFlags);
            if (root.TreeHash != null) writer.WriteDigest(root.TreeHash);
            if (root.DirsDigest != null) writer.WriteDigest(root.DirsDigest);
            if (root.FileCount is { } fc) writer.WriteInt64(fc);
            if (root.LogicalBytes is { } lb) writer.WriteInt64(lb);
            if (root.Depth is { } depth) writer.WriteInt32(depth);
            if (root.PolicyVersion != null) writer.WriteString(root.PolicyVersion);

            writer.WriteInt32(root.Proof.Length);
            foreach (var stamp in root.Proof)
            {
                writer.WriteGuid(Guid.ParseExact(stamp.Id.Value, "N"));
                if (stamp.Digest is not { Length: 32 }) throw new InvalidDataException("Invalid proof digest.");
                writer.WriteBytes(stamp.Digest);
            }

            writer.WriteInt32(root.Pages.Length);
            byte[] prevPath = [];
            foreach (var fence in root.Pages)
            {
                prevPath = writer.WritePrefixedString(fence.Last, prevPath);
                writer.WriteDigest(fence.Digest);
                writer.WriteInt32(fence.Count);
            }
            return writer.ToArray();
        }

        internal static PageRoot DecodeRoot(ReadOnlySpan<byte> body)
        {
            var reader = new BufferReader(body);
            if (!reader.ReadSpan(5).SequenceEqual(RootMagic)) throw new InvalidDataException("Invalid binary page root magic.");
            long count = reader.ReadInt64();
            byte metaFlags = reader.ReadByte();
            if ((metaFlags & ~0x3F) != 0) throw new InvalidDataException("Invalid binary page root flags.");
            string? treeHash = (metaFlags & 1) != 0 ? reader.ReadDigest() : null;
            string? dirsDigest = (metaFlags & 2) != 0 ? reader.ReadDigest() : null;
            long? fileCount = (metaFlags & 4) != 0 ? reader.ReadInt64() : null;
            long? logicalBytes = (metaFlags & 8) != 0 ? reader.ReadInt64() : null;
            int? depth = (metaFlags & 16) != 0 ? reader.ReadInt32() : null;
            string? policyVersion = (metaFlags & 32) != 0 ? reader.ReadString() : null;

            int proofCount = reader.ReadInt32();
            if (proofCount is < 1 or > 1_000_000) throw new InvalidDataException("Invalid binary proof count.");
            var proof = new ManifestStamp[proofCount];
            for (int i = 0; i < proofCount; i++)
            {
                var gid = new GenerationId(reader.ReadGuid().ToString("N"));
                var digest = reader.ReadSpan(32).ToArray();
                proof[i] = new(gid, digest);
            }

            int pageCount = reader.ReadInt32();
            if (pageCount is < 1 or > 10_000_000) throw new InvalidDataException("Invalid binary page count.");
            var pages = new Fence[pageCount];
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < pageCount; i++)
            {
                string last = reader.ReadPrefixedString(ref scratch, ref prevLen);
                string digest = reader.ReadDigest();
                int rowCount = reader.ReadInt32();
                pages[i] = new(last, digest, rowCount);
            }
            reader.EnsureEnd();
            return new PageRoot(BinaryPageFormat, count, proof, pages)
            {
                TreeHash = treeHash,
                DirsDigest = dirsDigest,
                FileCount = fileCount,
                LogicalBytes = logicalBytes,
                Depth = depth,
                PolicyVersion = policyVersion
            };
        }

        internal static byte[] EncodeLeaf(Item[] rows)
        {
            var writer = new BufferWriter(rows.Length * 112 + 16);
            writer.WriteBytes(LeafMagic);
            writer.WriteInt32(rows.Length);
            byte[] prevPath = [];
            foreach (var row in rows)
            {
                var entry = row.Entry;
                prevPath = writer.WritePrefixedString(entry.RelativePath, prevPath);
                byte flags = (byte)((int)entry.Kind & 0x07);
                bool hasSha = entry.Sha256 != null;
                bool hasOwner = row.Owner.HasValue;
                bool hasOwnerPath = row.OwnerPath != null;
                bool hasLogicalId = row.LogicalId != Guid.Empty;
                bool hasExtras = entry.FileId.HasValue || entry.LinkTarget != null || entry.InternalAbsolute ||
                    entry.Mode.HasValue || entry.SnapshotOnly;
                if (hasSha) flags |= 0x08;
                if (hasOwner) flags |= 0x10;
                if (hasOwnerPath) flags |= 0x20;
                if (hasLogicalId) flags |= 0x40;
                if (hasExtras) flags |= 0x80;
                writer.WriteByte(flags);
                writer.WriteByte((byte)row.Policy);
                writer.WriteInt32((int)row.Attributes);
                writer.WriteInt64(entry.Length);
                writer.WriteInt64(entry.LastWriteUtcTicks);
                if (hasSha) writer.WriteDigest(entry.Sha256!);
                if (hasOwner) writer.WriteGuid(Guid.ParseExact(row.Owner!.Value.Value, "N"));
                if (hasOwnerPath) writer.WriteString(row.OwnerPath!);
                if (hasLogicalId) writer.WriteGuid(row.LogicalId);
                if (hasExtras)
                {
                    byte extra = 0;
                    if (entry.FileId.HasValue) extra |= 0x01;
                    if (entry.LinkTarget != null) extra |= 0x02;
                    if (entry.InternalAbsolute) extra |= 0x04;
                    if (entry.Mode.HasValue) extra |= 0x08;
                    if (entry.SnapshotOnly) extra |= 0x10;
                    writer.WriteByte(extra);
                    if (entry.FileId is { } fid) writer.WriteGuid(fid);
                    if (entry.LinkTarget != null) writer.WriteString(entry.LinkTarget);
                    if (entry.Mode is { } mode) writer.WriteInt32((int)mode);
                }
            }
            return writer.ToArray();
        }

        internal static Item[] DecodeLeaf(ReadOnlySpan<byte> body)
        {
            var reader = new BufferReader(body);
            if (!reader.ReadSpan(5).SequenceEqual(LeafMagic)) throw new InvalidDataException("Invalid binary leaf magic.");
            int count = reader.ReadInt32();
            if (count is < 1 or > LeafCount) throw new InvalidDataException("Invalid binary leaf row count.");
            var rows = new Item[count];
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < count; i++)
            {
                string path = reader.ReadPrefixedString(ref scratch, ref prevLen);
                byte flags = reader.ReadByte();
                var kind = (EntryKind)(flags & 0x07);
                var policy = (EntryPolicy)reader.ReadByte();
                var attrs = (FileAttributes)reader.ReadInt32();
                long length = reader.ReadInt64();
                long ticks = reader.ReadInt64();
                string? sha = (flags & 0x08) != 0 ? reader.ReadDigest() : null;
                GenerationId? owner = (flags & 0x10) != 0 ? new GenerationId(reader.ReadGuid().ToString("N")) : null;
                string? ownerPath = (flags & 0x20) != 0 ? reader.ReadString() : null;
                Guid logicalId = (flags & 0x40) != 0 ? reader.ReadGuid() : Guid.Empty;
                Guid? fileId = null;
                string? linkTarget = null;
                bool internalAbs = false;
                UnixFileMode? mode = null;
                bool snapshotOnly = false;
                if ((flags & 0x80) != 0)
                {
                    byte extra = reader.ReadByte();
                    if ((extra & ~0x1F) != 0) throw new InvalidDataException("Invalid binary leaf extra flags.");
                    if ((extra & 0x01) != 0) fileId = reader.ReadGuid();
                    if ((extra & 0x02) != 0) linkTarget = reader.ReadString();
                    internalAbs = (extra & 0x04) != 0;
                    if ((extra & 0x08) != 0) mode = (UnixFileMode)reader.ReadInt32();
                    snapshotOnly = (extra & 0x10) != 0;
                }
                var entry = new TreeEntry(path, kind, length, ticks, fileId, sha, linkTarget, internalAbs, mode)
                {
                    SnapshotOnly = snapshotOnly
                };
                rows[i] = new Item(entry, owner, attrs, policy)
                {
                    LogicalId = logicalId,
                    OwnerPath = ownerPath
                };
            }
            reader.EnsureEnd();
            return rows;
        }

        internal static byte[] EncodeDirHashes(Dictionary<string, byte[]> hashes)
        {
            var ordered = hashes.Keys.Order(StringComparer.Ordinal).ToArray();
            var writer = new BufferWriter(ordered.Length * 48 + 16);
            writer.WriteBytes(DirsMagic);
            writer.WriteInt32(ordered.Length);
            byte[] prev = [];
            foreach (string dir in ordered)
            {
                prev = writer.WritePrefixedString(dir, prev);
                var digest = hashes[dir];
                if (digest is not { Length: 32 }) throw new InvalidDataException("Invalid directory hash.");
                writer.WriteBytes(digest);
            }
            return writer.ToArray();
        }

        internal static Dictionary<string, byte[]> DecodeDirHashes(ReadOnlySpan<byte> body)
        {
            var reader = new BufferReader(body);
            if (!reader.ReadSpan(5).SequenceEqual(DirsMagic)) throw new InvalidDataException("Invalid binary dir-hashes magic.");
            int count = reader.ReadInt32();
            if (count is < 1 or > 10_000_000) throw new InvalidDataException("Invalid binary dir-hashes count.");
            var result = new Dictionary<string, byte[]>(count, ReFS.PathComparer);
            byte[] scratch = new byte[512];
            int prevLen = 0;
            for (int i = 0; i < count; i++)
            {
                string dir = reader.ReadPrefixedString(ref scratch, ref prevLen);
                byte[] digest = reader.ReadSpan(32).ToArray();
                if (!result.TryAdd(dir, digest)) throw new InvalidDataException("Duplicate directory hash.");
            }
            reader.EnsureEnd();
            return result;
        }

        private sealed class BufferWriter(int initialCapacity)
        {
            private readonly ArrayBufferWriter<byte> buffer = new(initialCapacity);

            internal void WriteByte(byte value)
            {
                var span = buffer.GetSpan(1);
                span[0] = value;
                buffer.Advance(1);
            }

            internal void WriteBytes(ReadOnlySpan<byte> bytes) => buffer.Write(bytes);

            internal void WriteInt32(int value)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buffer.GetSpan(4), value);
                buffer.Advance(4);
            }

            internal void WriteInt64(long value)
            {
                BinaryPrimitives.WriteInt64LittleEndian(buffer.GetSpan(8), value);
                buffer.Advance(8);
            }

            internal void WriteVarUInt(uint value)
            {
                var span = buffer.GetSpan(5);
                int n = 0;
                while (value >= 0x80)
                {
                    span[n++] = (byte)(value | 0x80);
                    value >>= 7;
                }
                span[n++] = (byte)value;
                buffer.Advance(n);
            }

            internal void WriteGuid(Guid value)
            {
                value.TryWriteBytes(buffer.GetSpan(16));
                buffer.Advance(16);
            }

            internal void WriteDigest(string hex)
            {
                if (!ReFS.IsDigest(hex)) throw new InvalidDataException("Invalid digest.");
                var dest = buffer.GetSpan(32);
                if (Convert.FromHexString(hex, dest, out _, out int written) != OperationStatus.Done || written != 32)
                    throw new InvalidDataException("Invalid digest.");
                buffer.Advance(32);
            }

            internal void WriteString(string text)
            {
                int count = Encoding.UTF8.GetByteCount(text);
                WriteVarUInt((uint)count);
                Encoding.UTF8.GetBytes(text, buffer.GetSpan(count));
                buffer.Advance(count);
            }

            internal byte[] WritePrefixedString(string text, byte[] previous)
            {
                byte[] current = Encoding.UTF8.GetBytes(text);
                int max = Math.Min(previous.Length, current.Length);
                int shared = 0;
                while (shared < max && previous[shared] == current[shared]) shared++;
                WriteVarUInt((uint)shared);
                WriteVarUInt((uint)(current.Length - shared));
                if (current.Length > shared) WriteBytes(current.AsSpan(shared));
                return current;
            }

            internal byte[] ToArray() => buffer.WrittenSpan.ToArray();
        }

        private ref struct BufferReader(ReadOnlySpan<byte> data)
        {
            private readonly ReadOnlySpan<byte> data = data;
            private int pos;

            internal byte ReadByte()
            {
                if (pos >= data.Length) throw new InvalidDataException("Truncated binary page.");
                return data[pos++];
            }

            internal ReadOnlySpan<byte> ReadSpan(int length)
            {
                if (length < 0 || length > data.Length - pos) throw new InvalidDataException("Truncated binary page.");
                var slice = data.Slice(pos, length);
                pos += length;
                return slice;
            }

            internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(ReadSpan(4));
            internal long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(ReadSpan(8));
            internal Guid ReadGuid() => new(ReadSpan(16));
            internal string ReadDigest() => Convert.ToHexString(ReadSpan(32));

            internal uint ReadVarUInt()
            {
                uint result = 0;
                int shift = 0;
                while (true)
                {
                    if (shift >= 35) throw new InvalidDataException("Invalid varint in binary page.");
                    byte b = ReadByte();
                    result |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) return result;
                    shift += 7;
                }
            }

            internal string ReadString()
            {
                uint len = ReadVarUInt();
                if (len > 65536) throw new InvalidDataException("Oversized string in binary page.");
                try { return StrictUtf8.GetString(ReadSpan((int)len)); }
                catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 in binary page.", e); }
            }

            internal string ReadPrefixedString(ref byte[] scratch, ref int prevLen)
            {
                uint sharedU = ReadVarUInt();
                uint suffixU = ReadVarUInt();
                if (sharedU > (uint)prevLen || suffixU > 65536) throw new InvalidDataException("Invalid prefix-compressed path.");
                int shared = (int)sharedU, suffix = (int)suffixU;
                int total = shared + suffix;
                if (total > 65536) throw new InvalidDataException("Oversized path in binary page.");
                if (total > scratch.Length) Array.Resize(ref scratch, Math.Max(total, scratch.Length * 2));
                if (suffix > 0) ReadSpan(suffix).CopyTo(scratch.AsSpan(shared));
                prevLen = total;
                try { return StrictUtf8.GetString(scratch, 0, total); }
                catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid UTF-8 path in binary page.", e); }
            }

            internal void EnsureEnd()
            {
                if (pos != data.Length) throw new InvalidDataException("Trailing bytes in binary page.");
            }
        }
    }
}
