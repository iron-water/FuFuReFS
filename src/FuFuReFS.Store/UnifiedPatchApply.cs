using System.Security.Cryptography;

namespace FuFuReFS.Store;

public sealed partial class SnapshotStore
{
    /// <summary>Exactly validate a unified patch against the expected head and preview every file change
    /// without writing anything. The patch is checked against <paramref name="expectedHead"/>; the current
    /// branch head is reported separately so a stale preview never claims it can apply. Context, removed
    /// lines, hunk coordinates, line counts, BOM characters and no-newline markers must match exactly.</summary>
    public UnifiedPatchPreview PreviewUnifiedPatch(string branch, GenerationId expectedHead, string patch,
        UnifiedPatchApplyOptions? options = null, CancellationToken ct = default) =>
        PreviewUnifiedPatch(branch, expectedHead, UnifiedPatch.Parse(patch, null, ct), options, ct);

    /// <summary>Exactly validate a parsed unified patch against the expected head and preview every file
    /// change without writing anything.</summary>
    public UnifiedPatchPreview PreviewUnifiedPatch(string branch, GenerationId expectedHead, UnifiedPatchDocument patch,
        UnifiedPatchApplyOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        _ = expectedHead.Key;
        ArgumentNullException.ThrowIfNull(patch);
        options ??= new();
        ValidatePatchApplyOptions(options);
        using var access = Enter(ct);
        var observed = Head(branch);
        var state = ReadSnapshot(expectedHead, ct);
        var plan = PlanUnifiedPatch(expectedHead, state, patch, options, ct);
        return new UnifiedPatchPreview
        {
            ExpectedHead = expectedHead,
            ObservedHead = observed,
            Directories = plan.Directories.AsReadOnly(),
            Files = plan.Files.Select(f => f.Change).ToArray()
        };
    }

    /// <summary>Parse and atomically apply a unified patch in one <see cref="ChangeSet"/> committed
    /// against the exact expected branch head. All file sections are validated before anything is queued;
    /// a stale head returns Published=false without validating or rebasing, and a failed validation throws
    /// before any generation is staged.</summary>
    public UnifiedPatchResult ApplyUnifiedPatch(string branch, GenerationId expectedHead, string patch,
        UnifiedPatchApplyOptions? options = null, CancellationToken ct = default) =>
        ApplyUnifiedPatch(branch, expectedHead, UnifiedPatch.Parse(patch, null, ct), options, ct);

    /// <summary>Atomically apply a parsed unified patch in one <see cref="ChangeSet"/> committed against
    /// the exact expected branch head. File contents, absence, context lines and ordering are validated
    /// exactly at the expected head before a single generation is staged.</summary>
    public UnifiedPatchResult ApplyUnifiedPatch(string branch, GenerationId expectedHead, UnifiedPatchDocument patch,
        UnifiedPatchApplyOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        _ = expectedHead.Key;
        ArgumentNullException.ThrowIfNull(patch);
        options ??= new();
        ValidatePatchApplyOptions(options);
        UnifiedPatchPlan plan;
        using (var access = Enter(ct))
        {
            var observed = Head(branch);
            if (observed != expectedHead)
                return new UnifiedPatchResult { Published = false, Head = observed, Changed = false };
            var state = ReadSnapshot(expectedHead, ct);
            plan = PlanUnifiedPatch(expectedHead, state, patch, options, ct);
        }
        ct.ThrowIfCancellationRequested();
        using var batch = BeginChanges(branch, expectedHead);
        foreach (string directory in plan.Directories) batch.CreateDirectory(directory);
        foreach (var file in plan.Files)
        {
            switch (file.Change.Action)
            {
                case UnifiedPatchAction.Create:
                case UnifiedPatchAction.Modify:
                    batch.Write(file.Change.Path, file.Content!);
                    break;
                case UnifiedPatchAction.Delete:
                    batch.Delete(file.Change.Path);
                    break;
                default:
                    throw new InvalidDataException("Unsupported unified patch action: " + file.Change.Action);
            }
        }
        var committed = batch.Commit(ct);
        if (!committed.Published)
            return new UnifiedPatchResult { Published = false, Head = committed.Head, Changed = false };
        return new UnifiedPatchResult
        {
            Published = true,
            Head = committed.Head,
            Changed = committed.Head != expectedHead,
            Directories = plan.Directories.AsReadOnly(),
            Files = plan.Files.Select(f => f.Change).ToArray()
        };
    }

    private sealed record PlannedPatchFile(UnifiedPatchFileChange Change, byte[]? Content);

    private sealed class UnifiedPatchPlan
    {
        internal List<PlannedPatchFile> Files { get; } = [];
        internal List<string> Directories { get; } = [];
    }

    private UnifiedPatchPlan PlanUnifiedPatch(GenerationId expectedHead, ReadState state, UnifiedPatchDocument patch,
        UnifiedPatchApplyOptions options, CancellationToken ct)
    {
        if (state.PolicyVersion != Options.PolicyVersion)
            throw new InvalidOperationException("Path policy changed. Recapture the tree first.");
        var plan = new UnifiedPatchPlan();
        if (patch.Files.Count == 0) return plan;
        var targets = new HashSet<string>(patch.Files.Select(f => f.Path), ReFS.PathComparer);
        var plannedDirectories = new HashSet<string>(ReFS.PathComparer);
        long totalBytes = 0;
        foreach (var file in patch.Files)
        {
            ct.ThrowIfCancellationRequested();
            string path = file.Path;
            var existing = state.Items.Get(path);
            if (PolicyOf(path) != EntryPolicy.Track || existing is { Policy: not EntryPolicy.Track } ||
                existing?.Entry.SnapshotOnly == true)
                throw new IOException("Not a tracked path: " + path);
            switch (file.Action)
            {
                case UnifiedPatchAction.Create:
                    if (existing != null)
                        throw new InvalidDataException("Patch creates a path that already exists at the expected head: " + path);
                    break;
                case UnifiedPatchAction.Modify:
                case UnifiedPatchAction.Delete:
                    if (existing == null)
                        throw new InvalidDataException("Patch path is absent at the expected head: " + path);
                    if (existing.Entry.Kind != EntryKind.File)
                        throw new InvalidDataException("Patch path is not a regular file: " + path);
                    break;
                default:
                    throw new InvalidDataException("Unsupported unified patch action: " + file.Action);
            }
            CheckPatchAncestors(state, path, file.Action, options, targets, plannedDirectories, plan, ct);
            byte[]? oldBytes = null;
            var oldLayout = UnifiedPatchText.Layout.Empty;
            if (file.Action != UnifiedPatchAction.Create)
            {
                if (!VersionAvailable(expectedHead, existing!, ct))
                    throw new InvalidOperationException("The stored content is no longer retained: " + path);
                if (existing!.Entry.Length > options.MaxFileBytes)
                    throw new NotSupportedException("File exceeds MaxFileBytes (" + options.MaxFileBytes + "): " + path);
                oldBytes = ReadPayloadVerified(existing);
                oldLayout = UnifiedPatchText.Decode(oldBytes, path, options.MaxFileBytes, options.MaxLines, "Patch target");
            }
            byte[]? newBytes = null;
            if (file.Action == UnifiedPatchAction.Delete)
            {
                var remaining = ApplyFileHunks(oldLayout, file, options, path, ct);
                if (remaining.Lines.Length != 0)
                    throw new InvalidDataException("Delete patch does not remove every line of the file: " + path);
            }
            else
            {
                var result = ApplyFileHunks(oldLayout, file, options, path, ct);
                newBytes = UnifiedPatchText.Encode(result.Lines, path, options.MaxFileBytes, options.MaxLines, "Patch result");
            }
            bool changed = file.Action switch
            {
                UnifiedPatchAction.Create => true,
                UnifiedPatchAction.Delete => true,
                _ => !oldBytes!.AsSpan().SequenceEqual(newBytes)
            };
            long newLength = newBytes?.LongLength ?? 0;
            totalBytes += newLength;
            if (totalBytes > options.MaxTotalBytes)
                throw new NotSupportedException("Unified patch output exceeds MaxTotalBytes (" + options.MaxTotalBytes + ").");
            int linesAdded = 0, linesRemoved = 0;
            foreach (var hunk in file.Hunks)
                foreach (var line in hunk.Lines)
                {
                    if (line.Kind == UnifiedPatchLineKind.Add) linesAdded++;
                    else if (line.Kind == UnifiedPatchLineKind.Remove) linesRemoved++;
                }
            plan.Files.Add(new PlannedPatchFile(new UnifiedPatchFileChange
            {
                Path = path,
                Action = file.Action,
                Existed = existing != null,
                OldLength = existing?.Entry.Length ?? 0,
                NewLength = newLength,
                OldSha256 = existing?.Entry.Sha256,
                NewSha256 = newBytes == null ? null : Convert.ToHexString(SHA256.HashData(newBytes)),
                Hunks = file.Hunks.Count,
                LinesAdded = linesAdded,
                LinesRemoved = linesRemoved,
                ContentChanged = changed
            }, newBytes));
        }
        return plan;
    }

    private void CheckPatchAncestors(ReadState state, string path, UnifiedPatchAction action, UnifiedPatchApplyOptions options,
        HashSet<string> targets, HashSet<string> plannedDirectories, UnifiedPatchPlan plan, CancellationToken ct)
    {
        for (int slash = path.IndexOf(Path.DirectorySeparatorChar); slash >= 0;
             slash = path.IndexOf(Path.DirectorySeparatorChar, slash + 1))
        {
            ct.ThrowIfCancellationRequested();
            string ancestor = path[..slash];
            if (targets.Contains(ancestor))
                throw new InvalidDataException("Conflicting patch paths: " + ancestor + " is both a file target and a parent directory.");
            var item = state.Items.Get(ancestor);
            if (item != null)
            {
                if (item.Entry.Kind != EntryKind.Directory)
                    throw new InvalidDataException("Patch parent is not a directory: " + ancestor);
                if (PolicyOf(ancestor) != EntryPolicy.Track || item.Policy != EntryPolicy.Track || item.Entry.SnapshotOnly)
                    throw new IOException("Not a tracked path: " + ancestor);
                continue;
            }
            if (PolicyOf(ancestor) != EntryPolicy.Track)
                throw new IOException("Not a tracked path: " + ancestor);
            if (action != UnifiedPatchAction.Create)
                throw new InvalidDataException("Patch parent directory is absent: " + ancestor);
            if (!options.CreateMissingDirectories)
                throw new DirectoryNotFoundException("Parent directory does not exist: " + ancestor);
            if (plannedDirectories.Add(ancestor)) plan.Directories.Add(ancestor);
        }
    }

    private static UnifiedPatchText.Layout ApplyFileHunks(UnifiedPatchText.Layout oldLayout, UnifiedPatchFile file,
        UnifiedPatchApplyOptions options, string path, CancellationToken ct)
    {
        var oldLines = oldLayout.Lines;
        var output = new List<UnifiedPatchText.Line>(oldLines.Length + 8);
        int oldCursor = 0;
        foreach (var hunk in file.Hunks)
        {
            ct.ThrowIfCancellationRequested();
            int oldIndex = hunk.OldCount == 0 ? hunk.OldStart : hunk.OldStart - 1;
            int newIndex = hunk.NewCount == 0 ? hunk.NewStart : hunk.NewStart - 1;
            if (oldIndex < oldCursor || oldIndex > oldLines.Length || newIndex < 0 ||
                newIndex != output.Count + (oldIndex - oldCursor))
                throw new InvalidDataException("Hunk coordinates do not match the file: " + path +
                    " at old line " + hunk.OldStart + ".");
            for (int i = oldCursor; i < oldIndex; i++) AppendLine(output, oldLines[i], options.MaxLines, path);
            oldCursor = oldIndex;
            int oldUsed = 0, newUsed = 0;
            foreach (var line in hunk.Lines)
            {
                ct.ThrowIfCancellationRequested();
                switch (line.Kind)
                {
                    case UnifiedPatchLineKind.Context:
                    {
                        if (oldCursor >= oldLines.Length)
                            throw new InvalidDataException("Patch context extends beyond the end of the file: " + path +
                                " at old line " + (oldCursor + 1) + ".");
                        var actual = oldLines[oldCursor];
                        MatchPatchLine(actual, line, path, oldCursor + 1);
                        AppendLine(output, actual, options.MaxLines, path);
                        oldCursor++;
                        oldUsed++;
                        newUsed++;
                        break;
                    }
                    case UnifiedPatchLineKind.Remove:
                    {
                        if (oldCursor >= oldLines.Length)
                            throw new InvalidDataException("Patch removal extends beyond the end of the file: " + path +
                                " at old line " + (oldCursor + 1) + ".");
                        var actual = oldLines[oldCursor];
                        MatchPatchLine(actual, line, path, oldCursor + 1);
                        oldCursor++;
                        oldUsed++;
                        break;
                    }
                    case UnifiedPatchLineKind.Add:
                        if (line.NoNewline && line.Text.Length == 0)
                            throw new InvalidDataException("An empty added line cannot carry a no-newline marker: " + path);
                        AppendLine(output, new UnifiedPatchText.Line(line.Text,
                            ResolveAddedTerminator(oldLayout, file, line, options)), options.MaxLines, path);
                        newUsed++;
                        break;
                    default:
                        throw new InvalidDataException("Unsupported hunk line kind: " + line.Kind);
                }
            }
            if (oldUsed != hunk.OldCount || newUsed != hunk.NewCount)
                throw new InvalidDataException("Hunk line counts do not match its header: " + path);
        }
        for (int i = oldCursor; i < oldLines.Length; i++) AppendLine(output, oldLines[i], options.MaxLines, path);
        for (int i = 0; i < output.Count - 1; i++)
            if (!output[i].HasNewLine)
                throw new InvalidDataException("A no-newline line is not the final line of the file: " + path);
        return new UnifiedPatchText.Layout(output.ToArray(), UnifiedPatchText.Dominant(output));
    }

    private static void AppendLine(List<UnifiedPatchText.Line> output, UnifiedPatchText.Line line, int maxLines, string path)
    {
        if (output.Count >= maxLines)
            throw new NotSupportedException("Patch result exceeds MaxLines (" + maxLines + "): " + path);
        output.Add(line);
    }

    private static void MatchPatchLine(UnifiedPatchText.Line actual, UnifiedPatchLine expected, string path, int lineNumber)
    {
        if (!string.Equals(actual.Text, expected.Text, StringComparison.Ordinal) ||
            actual.HasNewLine != !expected.NoNewline)
            throw new InvalidDataException("Patch context does not match " + path + " at old line " + lineNumber + ".");
    }

    private static string ResolveAddedTerminator(UnifiedPatchText.Layout oldLayout, UnifiedPatchFile file,
        UnifiedPatchLine line, UnifiedPatchApplyOptions options)
    {
        if (line.NoNewline) return "";
        return options.NewLine switch
        {
            UnifiedPatchNewLine.Lf => "\n",
            UnifiedPatchNewLine.CrLf => "\r\n",
            UnifiedPatchNewLine.Cr => "\r",
            UnifiedPatchNewLine.Auto => AutoTerminator(oldLayout, file, line),
            _ => throw new ArgumentOutOfRangeException(nameof(options), "Unknown newline mode.")
        };
    }

    private static string AutoTerminator(UnifiedPatchText.Layout oldLayout, UnifiedPatchFile file, UnifiedPatchLine line)
    {
        if (file.Action == UnifiedPatchAction.Create)
        {
            if (line.TransportNewLine.Length != 0) return line.TransportNewLine;
            if (file.PreferredNewLine.Length != 0) return file.PreferredNewLine;
            return "\n";
        }
        if (oldLayout.DominantNewLine.Length != 0) return oldLayout.DominantNewLine;
        if (file.PreferredNewLine.Length != 0) return file.PreferredNewLine;
        return "\n";
    }

    private static void ValidatePatchApplyOptions(UnifiedPatchApplyOptions options)
    {
        if (!Enum.IsDefined(options.NewLine))
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown newline mode.");
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxFileBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLines, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxTotalBytes);
    }
}
