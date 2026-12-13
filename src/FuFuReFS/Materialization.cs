namespace FuFuReFS;

public static partial class ReFS
{
    /// <summary>Adds a missing directory to a partial clone. The caller must keep the original baseline stable.</summary>
    public static CloneReport MaterializeSubtree(string sourceRoot, string destinationRoot, string relativePath,
        CloneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (src, dest, o) = Prepare(sourceRoot, destinationRoot, options, cancellationToken);
        if (!Directory.Exists(dest)) throw new DirectoryNotFoundException(dest);
        NoLinks(dest);
        ValidateNonOverlapping(src, dest);
        string relative = CheckedRelative(relativePath);
        string from = Path.Combine(src, relative);
        NoLinks(from);
        if (!Directory.Exists(from)) throw new DirectoryNotFoundException(from);
        string to = Path.Combine(dest, relative);
        var created = new Stack<string>();
        try
        {
            string parent = dest;
            foreach (string part in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                parent = Path.Combine(parent, part);
                if (Directory.Exists(parent)) NoLinks(parent);
                else
                {
                    Native.NewDirectory(parent);
                    created.Push(parent);
                }
            }
            var result = CloneDirectory(from, to, o with { Links = ResolveLinkMapping(src, dest, o) }, cancellationToken);
            return result with { Directories = result.Directories + created.Count };
        }
        catch
        {
            // Never remove pre-existing parents or an entry another writer put in a new parent.
            while (created.TryPop(out string? path))
                try { Directory.Delete(path); } catch (IOException) { break; } catch (UnauthorizedAccessException) { break; }
            throw;
        }
    }

    private static readonly System.Buffers.SearchValues<char> InvalidNameChars =
        System.Buffers.SearchValues.Create(Path.GetInvalidFileNameChars());

    internal static string CheckedRelative(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string relative = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        ReadOnlySpan<char> rest = relative;
        while (true)
        {
            int end = rest.IndexOf(Path.DirectorySeparatorChar);
            var part = end < 0 ? rest : rest[..end];
            if (part.IsEmpty || part.SequenceEqual(".") || part.SequenceEqual("..") || part.ContainsAny(InvalidNameChars) ||
                OperatingSystem.IsWindows() && part[^1] is '.' or ' ')
                throw new ArgumentException("Expected a normalized path relative to the tree root.", nameof(path));
            if (end < 0) return relative;
            rest = rest[(end + 1)..];
        }
    }
}
