namespace FuFuReFS.Store;

public sealed partial class ExtentStore
{
    // One immutable recipe is opened and validated once per operation, even when several slices reference it.
    private sealed class RecipeCache(ChunkStore store, CancellationToken ct)
    {
        private readonly Dictionary<string, ChunkStore.ChunkRef[]> recipes = new(StringComparer.Ordinal);

        // The records of one span, authenticated against the slice root and byte length held by its manifest.
        internal ChunkStore.ChunkRef[] Slice(ExtentSpan span)
        {
            if (!recipes.TryGetValue(span.Recipe, out var all))
                recipes[span.Recipe] = all = store.RecipeChunks(span.Recipe, ct);
            if (span.FirstChunk > all.Length - span.ChunkCount) throw new InvalidDataException("Invalid extent slice.");
            var (root, length) = store.SliceRoot(all, span.FirstChunk, span.ChunkCount);
            if (root != span.MerkleRoot || length != span.Length)
                throw new InvalidDataException("Invalid extent slice: " + span.Recipe);
            return all[span.FirstChunk..(span.FirstChunk + span.ChunkCount)];
        }
    }

    // A chunk boundary at or inside one extent, with the authenticated records of that extent when it is split.
    private readonly record struct ExtentCut(int Entry, int Chunk, long Position, long EntryStart, ChunkStore.ChunkRef[]? Records);

    /// <summary>Replaces bytes [offset, offset+remove) with the remaining input. Only the new bytes and the chunks
    /// broken by the cut are chunked: retained extents are reused as slices and the boundary extents are trimmed
    /// at chunk boundaries. Before the root is published the composed content is read back, and its whole-file
    /// SHA-256 and length must match its extent slices. Throws FileNotFoundException when the identifier has no
    /// root.</summary>
    public ExtentFile ReplaceRange(string fileId, long offset, long remove, Stream input, CancellationToken ct = default)
    {
        ValidateId(fileId);
        ArgumentNullException.ThrowIfNull(input);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (remove < 0) throw new ArgumentOutOfRangeException(nameof(remove));
        using var gate = chunks.Gate(ct);
        var (_, current) = Resolve(fileId, ct);
        if (offset > current.Length || remove > current.Length - offset)
            throw new ArgumentOutOfRangeException(nameof(remove), "Replacement range exceeds the file.");

        var recipes = new RecipeCache(chunks, ct);
        var floor = Cut(recipes, current, offset, floor: true);
        var ceiling = Cut(recipes, current, offset + remove, floor: false);
        var spans = new List<ExtentSpan>(current.Spans.Count + 2);
        for (int i = 0; i < floor.Entry; i++) spans.Add(current.Spans[i]);
        if (floor.Chunk > 0)
        {
            var source = current.Spans[floor.Entry];
            spans.Add(source with
            {
                ChunkCount = floor.Chunk,
                Length = floor.Position - floor.EntryStart,
                MerkleRoot = chunks.SliceRoot(floor.Records!, 0, floor.Chunk).Root
            });
        }
        byte[] head = floor.Position < offset
            ? ReadSlice(recipes, current.Spans[floor.Entry], floor.EntryStart, floor.Position, offset, ct)
            : [];
        byte[] tail = offset + remove < ceiling.Position
            ? ReadSlice(recipes, current.Spans[ceiling.Entry], ceiling.EntryStart, offset + remove, ceiling.Position, ct)
            : [];
        spans.AddRange(AppendExtents(new ExtentConcatStream(head, input, tail), ct, out long added));
        if (ceiling.Entry < current.Spans.Count)
        {
            var source = current.Spans[ceiling.Entry];
            if (ceiling.Chunk == 0)
            {
                for (int i = ceiling.Entry; i < current.Spans.Count; i++) spans.Add(current.Spans[i]);
            }
            else
            {
                if (ceiling.Chunk < source.ChunkCount)
                {
                    int remaining = source.ChunkCount - ceiling.Chunk;
                    spans.Add(source with
                    {
                        FirstChunk = source.FirstChunk + ceiling.Chunk,
                        ChunkCount = remaining,
                        Length = source.Length - (ceiling.Position - ceiling.EntryStart),
                        MerkleRoot = chunks.SliceRoot(ceiling.Records!, ceiling.Chunk, remaining).Root
                    });
                }
                for (int i = ceiling.Entry + 1; i < current.Spans.Count; i++) spans.Add(current.Spans[i]);
            }
        }
        var (sha256, length) = Replay(recipes, spans, Stream.Null, ct);
        if (length != LengthOf(spans)) throw new InvalidDataException("Stored extents do not reproduce the replacement.");
        var manifest = PublishManifest(sha256, spans, ct);
        return PublishRoot(fileId, manifest, added);
    }

    // Largest chunk boundary at or before position (floor), or smallest boundary at or after it (ceiling).
    private ExtentCut Cut(RecipeCache recipes, ExtentManifest manifest, long position, bool floor)
    {
        long start = 0;
        for (int i = 0; i < manifest.Spans.Count; i++)
        {
            var span = manifest.Spans[i];
            long end = start + span.Length;
            if (position >= end) { start = end; continue; }
            if (position <= start) return new(i, 0, start, start, null);
            long delta = position - start;
            var records = recipes.Slice(span);
            long run = 0;
            int chunk = 0;
            if (floor)
                while (chunk < records.Length && run + records[chunk].Length <= delta) { run += records[chunk].Length; chunk++; }
            else
                while (chunk < records.Length && run < delta) { run += records[chunk].Length; chunk++; }
            return new(i, chunk, start + run, start, records);
        }
        return new(manifest.Spans.Count, 0, start, start, null);
    }

    // Reads old[from, to) of one span. Both bounds lie inside one chunk, so at most one boundary chunk is opened.
    private byte[] ReadSlice(RecipeCache recipes, ExtentSpan span, long entryStart, long from, long to, CancellationToken ct)
    {
        long count = to - from;
        if (count <= 0) return [];
        if (count > ChunkStore.MaxChunk || from < entryStart || to > entryStart + span.Length)
            throw new InvalidDataException("Invalid extent slice range.");
        using var memory = new MemoryStream((int)count);
        chunks.ReplayChunks(recipes.Slice(span), from - entryStart, count, memory, ct);
        return memory.ToArray();
    }
}
