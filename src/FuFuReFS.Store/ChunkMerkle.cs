using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class ChunkStore
{
    // SplitMix64 constants and seed are part of format v1. Boundary selection is only a reuse hint;
    // all content and structure are independently authenticated by SHA-256, never the rolling gear value.
    private static ulong[] MakeGear()
    {
        var gear = new ulong[256];
        unchecked
        {
            ulong seed = 0;
            for (int i = 0; i < gear.Length; i++)
            {
                ulong z = seed += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                gear[i] = z ^ (z >> 31);
            }
        }
        return gear;
    }

    // Incremental binary tree, one pending left child per level. Never duplicate odd leaves.
    // Leaf = H(0 || u32LE(size) || chunk SHA), node = H(1 || left || right).
    // Root = H(2 || u64LE(total) || u32LE(count) || remaining subtrees in left-to-right order).
    private sealed class Merkle
    {
        private readonly byte[] pending = new byte[32 * 31];
        internal int Count { get; private set; }
        internal long Length { get; private set; }

        internal void Add(ReadOnlySpan<byte> record)
        {
            int n = Count;
            Count = checked(n + 1);
            Length = checked(Length + BinaryPrimitives.ReadInt32LittleEndian(record));
            Span<byte> input = stackalloc byte[65];
            Span<byte> digest = stackalloc byte[32];
            input[0] = 0;
            record.CopyTo(input[1..]);
            SHA256.HashData(input[..(RecordSize + 1)], digest);
            int offset = 0;
            for (; (n & 1) != 0; n >>= 1, offset += 32)
            {
                input[0] = 1;
                pending.AsSpan(offset, 32).CopyTo(input[1..]);
                digest.CopyTo(input[33..]);
                SHA256.HashData(input, digest);
            }
            digest.CopyTo(pending.AsSpan(offset));
        }

        internal string Root()
        {
            Span<byte> input = stackalloc byte[13 + 31 * 32];
            input[0] = 2;
            BinaryPrimitives.WriteInt64LittleEndian(input[1..], Length);
            BinaryPrimitives.WriteInt32LittleEndian(input[9..], Count);
            int size = 13;
            for (int level = 30; level >= 0; level--)
            {
                if ((Count & (1 << level)) == 0) continue;
                pending.AsSpan(level * 32, 32).CopyTo(input[size..]);
                size += 32;
            }
            return Convert.ToHexString(SHA256.HashData(input[..size]));
        }
    }
}
