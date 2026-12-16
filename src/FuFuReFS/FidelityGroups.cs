using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace FuFuReFS;

/// <summary>
/// Finds the hard-link groups of a clone source without following links. Entries are selected exactly like
/// <see cref="ReFS.CloneDirectory"/>: the Include/Exclude filter prunes a directory before it is opened and
/// <see cref="CloneOptions.Policy"/> excludes entries and their subtrees the same way. Only source entries that
/// report more than one link enter the group map, so a tree without hard links keeps no identity state.
/// <see cref="CloneOptions.Policy"/> is called once per entry in this pass as well, so it must be deterministic.
/// </summary>
internal static class FidelityGroups
{
    internal readonly record struct Entry(string Name, bool IsDirectory, bool Link);

    /// <summary>Groups with at least two source members, each sorted ordinally for a deterministic anchor.</summary>
    internal sealed record Result(IReadOnlyList<string[]> Groups, long IdentityFailures, string? UnavailableReason)
    {
        internal static readonly Result Empty = new([], 0, null);
    }

    /// <summary>Enumerates one directory, including hidden and system entries and reparse points, without following them.</summary>
    internal static FileSystemEnumerable<Entry> Enumerate(string directory) => new(
        directory,
        static (ref FileSystemEntry e) =>
        {
            var attributes = e.Attributes;
            return new(e.FileName.ToString(), e.IsDirectory, attributes.HasFlag(FileAttributes.ReparsePoint));
        },
        ReFS.AllEntries);

    internal static Result Scan(string root, CloneOptions options, bool requireIdentities, CancellationToken ct)
    {
        string? unavailable = FidelityPlatform.Unavailable;
        if (unavailable is not null)
        {
            if (requireIdentities) throw new NotSupportedException("Hard-link identities are unavailable: " + unavailable);
            return new([], 0, unavailable);
        }

        var candidates = Candidates(root, options, ct);
        var first = new Dictionary<FidelityFileId, string>();
        var groups = new Dictionary<FidelityFileId, List<string>>();
        var gate = new object();
        var failures = new ConcurrentQueue<Exception>();
        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = options.MaxParallelism };
        Parallel.ForEach(candidates, parallel, path =>
        {
            try
            {
                // Only files that can share an inode with another entry matter: one link means no group.
                if (!FidelityPlatform.TryProbe(Path.Combine(root, path), out var probe) || !probe.Regular || probe.Links < 2) return;
                lock (gate)
                {
                    if (!first.TryGetValue(probe.Id, out string? anchor)) first.Add(probe.Id, path);
                    else if (groups.TryGetValue(probe.Id, out var members)) members.Add(path);
                    else groups.Add(probe.Id, [anchor, path]);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                failures.Enqueue(ex);
            }
        });
        // Without every identity a required group cannot be proven, so Require reports the first failure.
        if (requireIdentities && !failures.IsEmpty) ExceptionDispatchInfo.Throw(failures.First());
        var result = new string[groups.Count][];
        int index = 0;
        foreach (var members in groups.Values)
        {
            members.Sort(StringComparer.Ordinal);
            result[index++] = [.. members];
        }
        return new(result, failures.Count, null);
    }

    private static List<string> Candidates(string root, CloneOptions options, CancellationToken ct)
    {
        var selection = options.Filtered ? new PathSelection(options.Include, options.Exclude) : null;
        var policy = options.Policy;
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push("");
        while (pending.TryPop(out var relative))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in Enumerate(relative.Length == 0 ? root : Path.Combine(root, relative)))
            {
                ct.ThrowIfCancellationRequested();
                string child = relative.Length == 0 ? entry.Name : Path.Combine(relative, entry.Name);
                bool directory = entry.IsDirectory && !entry.Link;
                if (selection is not null && !selection.Allows(child, directory)) continue;
                if (policy is not null)
                {
                    var decision = policy(child);
                    if (!Enum.IsDefined(decision)) throw new ArgumentException("CloneOptions.Policy returned an undefined EntryPolicy value.", nameof(options));
                    if (decision == EntryPolicy.Exclude) continue;
                }
                // Links are cloned as links and are never a hard-link member, even when they name a file.
                if (entry.Link) continue;
                if (directory) pending.Push(child);
                else files.Add(child);
            }
        }
        return files;
    }
}
