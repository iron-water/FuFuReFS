using System.Diagnostics;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    // Hints are never roots. The existing v2 Owner + OwnerPath are the only durable references.
    // Collection may reclaim the hinted object between captures, even from another process.
    private const int SmallOwnerLimit = 4096;
    private readonly Dictionary<string, OwnerKey> smallOwners = new(StringComparer.Ordinal);
    private readonly Queue<string> smallOrder = new();
    private sealed class Choice(Item first)
    {
        internal Item Source = first;
        internal Item? Hint;
    }

    // Select physical owners before mutating the index or publishing the manifest. The caller holds
    // Enter() across validation and publication. A fresh owner goes through normal staging/readback;
    // duplicate live paths get a second guarded identity + content check instead of another write.
    private int ShareSmallFiles(string root, GenerationId id, List<Item> updates, CancellationToken ct, bool staged = false)
    {
        using var meter = Measure(StorePhase.ShareSmallFiles);
        int limit = Options.OwnerCapacity;
        var choices = new Dictionary<string, Choice>(StringComparer.Ordinal);
        foreach (var item in updates)
        {
            ct.ThrowIfCancellationRequested();
            if (choices.Count == limit) break;
            if (item.Owner != id || item.Entry.Length < 0 || !Options.ShareWholeFiles && item.Entry.Length >= SmallOwnerLimit) continue;
            string hash = item.Entry.Sha256!;
            if (!choices.ContainsKey(hash)) choices.Add(hash, new(item));
        }
        if (choices.Count == 0) return 0;
        var check = new List<Choice>();
        lock (smallOwners)
        {
            if (Options.PersistSmallFileHints && !loadedHints) LoadSmallHints(ct);
            if (smallOwners.Count != 0)
                foreach (var (hash, choice) in choices)
                    if (smallOwners.TryGetValue(hash, out var hint))
                    {
                        choice.Hint = choice.Source with { Owner = hint.Id, OwnerPath = hint.Name };
                        check.Add(choice);
                    }
        }
        CheckBatch(check.Count, i =>
        {
            var choice = check[i];
            var hint = choice.Hint!;
            try
            {
                if (ValidSmall(Source(hint), hint, stored: true)) choice.Source = hint;
            }
            catch (Exception e) when (ReFS.JournalUnavailable(e)) { } // Missing/stale owner: stage a new copy.
        });
        var aliases = new List<Item>();
        for (int i = 0; i < updates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = updates[i];
            if (item.Owner != id || item.Entry.Length < 0 || !Options.ShareWholeFiles && item.Entry.Length >= SmallOwnerLimit ||
                !choices.TryGetValue(item.Entry.Sha256!, out var choice)) continue;
            var source = choice.Source;
            if (ReferenceEquals(source, item) || source.Entry.Length != item.Entry.Length) continue;
            aliases.Add(item);
            updates[i] = item with { Owner = source.Owner, OwnerPath = source.SourcePath == item.Path ? null : source.SourcePath };
        }
        CheckBatch(aliases.Count, i =>
        {
            var item = aliases[i];
            if (staged)
            {
                // WriteRecipe has already flushed and hashed the real staging file. Only remove
                // aliases after their canonical replacement has itself been verified.
                string path = Path.Combine(root, ReFS.CheckedRelative(item.Path));
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            else if (!ValidSmall(Path.Combine(root, ReFS.CheckedRelative(item.Path)), item, stored: false))
                throw new IOException("Duplicate file changed during checkpoint: " + item.Path);
        });
        return aliases.Count;

        void CheckBatch(int count, Action<int> verify)
        {
            if (count == 0) return;
            try { ForFiles(count, ct, verify); }
            catch (AggregateException e) when (e.InnerExceptions.Count == 1)
            { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerExceptions[0]); }
        }

        bool ValidSmall(string path, Item item, bool stored)
        {
            ct.ThrowIfCancellationRequested();
            long start = meter == null ? 0 : Stopwatch.GetTimestamp();
            string digest;
            if (OperatingSystem.IsWindows())
            {
                using var handle = Native.OpenStoreFile(Native.LongPath(path), false, out var flags);
                if (Native.TryFileIdentity(handle) is not Guid actual || actual == Guid.Empty ||
                    (stored ? !flags.HasFlag(FileAttributes.ReadOnly) : actual != item.Entry.FileId)) return false;
                if (Native.GetFileSize(handle) != item.Entry.Length) return false;
                if (item.Entry.Length < SmallOwnerLimit) digest = ReFS.HashSmallPayload(handle, (int)item.Entry.Length, ct);
                else
                {
                    using var input = new FileStream(handle, FileAccess.Read, 1);
                    digest = ReFS.HashFile(input, ct, out long length);
                    if (length != item.Entry.Length) return false;
                }
            }
            else
            {
                ReFS.NoLinks(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                if (file.Length != item.Entry.Length || stored && !File.GetAttributes(file.SafeFileHandle).HasFlag(FileAttributes.ReadOnly)) return false;
                digest = ReFS.HashFile(file, ct, out _);
            }
            if (meter != null) lock (meter) meter.Hashed(start, item.Entry.Length);
            return digest == item.Entry.Sha256;
        }
    }

    private void AdmitSmall(string hash, OwnerKey owner)
    {
        if (!smallOwners.ContainsKey(hash))
        {
            if (smallOwners.Count == Options.OwnerCapacity) smallOwners.Remove(smallOrder.Dequeue());
            smallOrder.Enqueue(hash);
        }
        smallOwners[hash] = owner;
    }

    private void RememberSmallFiles(GenerationId id, List<Item> updates, CancellationToken ct)
    {
        lock (smallOwners)
        {
            bool changed = false;
            foreach (var item in updates)
            {
                if (item.Owner != id || item.OwnerPath != null || item.Entry.Length < 0 || !Options.ShareWholeFiles && item.Entry.Length >= SmallOwnerLimit) continue;
                AdmitSmall(item.Entry.Sha256!, new(id, item.Path));
                changed = true;
            }
            if (changed && Options.PersistSmallFileHints) SaveSmallHints(ct);
        }
    }
}
