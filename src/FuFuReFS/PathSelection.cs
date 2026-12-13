namespace FuFuReFS;

/// <summary>
/// Glob include/exclude filter for relative paths, evaluated one directory level at a time.
/// Patterns use '/' or '\' separators; '?' matches one character and '*' any run of characters inside a
/// segment, while a standalone '**' spans any number of segments. A pattern without wildcards names a literal
/// directory (or file) and implicitly covers its whole subtree. Matching is case-insensitive on Windows.
/// Absolute paths, '.'/'..' and empty segments are rejected.
/// </summary>
internal sealed class PathSelection
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly char[] Separators = ['/', '\\'];

    private readonly CompiledPattern[] _include;
    private readonly CompiledPattern[] _exclude;

    internal PathSelection(IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        _include = CompiledPattern.CompileAll(include, nameof(include));
        _exclude = CompiledPattern.CompileAll(exclude, nameof(exclude));
    }

    /// <summary>
    /// True when the entry survives the filter. Directories also pass while a descendant can still match, so
    /// callers may skip a subtree early; an excluded directory drops its whole subtree. Excludes win over includes.
    /// </summary>
    internal bool Allows(string relativePath, bool directory)
    {
        var segments = SplitPath(relativePath, nameof(relativePath));
        foreach (var pattern in _exclude)
            if ((pattern.Hits(segments) & (Hit.Exact | Hit.Ancestor)) != 0) return false;
        if (_include.Length == 0) return true;
        foreach (var pattern in _include)
        {
            var hits = pattern.Hits(segments);
            if ((hits & Hit.Exact) != 0 || directory && (hits & Hit.Prefix) != 0) return true;
        }
        return false;
    }

    private static string[] SplitPath(string path, string parameter)
    {
        if (string.IsNullOrEmpty(path)) throw new ArgumentException("Paths must not be empty.", parameter);
        if (Path.IsPathRooted(path) || path[0] is '/' or '\\')
            throw new ArgumentException("Paths must be relative: " + path, parameter);
        // One trailing separator is just "this is a directory"; every other empty segment is an error.
        var trimmed = path.Length > 1 && (path[^1] is '/' or '\\') ? path[..^1] : path;
        var segments = trimmed.Split(Separators);
        foreach (var segment in segments)
            if (segment.Length == 0 || segment is "." or "..")
                throw new ArgumentException("Invalid path segment '" + segment + "' in: " + path, parameter);
        return segments;
    }

    [Flags]
    private enum Hit
    {
        None = 0,
        /// <summary>The whole pattern matches the path.</summary>
        Exact = 1,
        /// <summary>The path consumes only a proper prefix of the pattern, so a descendant may still match.</summary>
        Prefix = 2,
        /// <summary>A proper ancestor of the path matches the pattern, so the whole subtree below is hit.</summary>
        Ancestor = 4
    }

    private sealed class CompiledPattern
    {
        private readonly Part[] _parts;
        private readonly bool _hasAnyDepth;
        private readonly int _literalDepth;

        private CompiledPattern(Part[] parts)
        {
            _parts = parts;
            _hasAnyDepth = Array.Exists(parts, static part => part.DoubleStar);
            if (_hasAnyDepth && parts[^1].DoubleStar)
            {
                int depth = 0;
                while (depth < parts.Length - 1 && parts[depth].IsLiteral) depth++;
                if (depth == parts.Length - 1) _literalDepth = depth;
            }
        }

        internal static CompiledPattern[] CompileAll(IReadOnlyList<string>? patterns, string parameter)
        {
            if (patterns is null || patterns.Count == 0) return [];
            var compiled = new CompiledPattern[patterns.Count];
            for (int i = 0; i < compiled.Length; i++) compiled[i] = Compile(patterns[i], parameter);
            return compiled;
        }

        private static CompiledPattern Compile(string pattern, string parameter)
        {
            var segments = SplitPath(pattern, parameter);
            var parts = new Part[segments.Length];
            for (int i = 0; i < parts.Length; i++)
                parts[i] = segments[i] == "**" ? Part.AnyDepth : new Part(segments[i]);
            // A literal pattern names a directory (or a file), so everything below it stays selected.
            if (parts[^1].IsLiteral) parts = [.. parts, Part.AnyDepth];
            return new CompiledPattern(parts);
        }

        /// <summary>Linear segment DP over '**' runs; no recursive or exponential backtracking.</summary>
        internal Hit Hits(string[] segments)
        {
            int count = _parts.Length;
            if (_literalDepth > 0) // plain "a/b" pattern: compare literals, the trailing '**' absorbs the rest
            {
                int matched = Math.Min(segments.Length, _literalDepth);
                for (int i = 0; i < matched; i++)
                    if (!_parts[i].Matches(segments[i])) return Hit.None;
                return segments.Length < _literalDepth ? Hit.Prefix : Hit.Exact;
            }
            if (!_hasAnyDepth)
            {
                int matched = Math.Min(segments.Length, count);
                for (int i = 0; i < matched; i++)
                    if (!_parts[i].Matches(segments[i])) return Hit.None;
                if (segments.Length > count) return Hit.Ancestor;
                return segments.Length == count ? Hit.Exact : Hit.Prefix;
            }

            int length = 2 * (count + 1);
            Span<bool> buffer = length <= 256 ? stackalloc bool[length] : new bool[length];
            var current = buffer[..(count + 1)];
            var next = buffer[(count + 1)..];
            current.Clear();
            current[0] = true;
            SkipAnyDepth(current);
            var hits = Hit.None;
            for (int i = 0; i < segments.Length; i++)
            {
                next.Clear();
                for (int pos = 0; pos < count; pos++)
                {
                    if (!current[pos]) continue;
                    if (_parts[pos].DoubleStar) next[pos] = true; // '**' consumes the segment and stays reachable
                    else if (_parts[pos].Matches(segments[i])) next[pos + 1] = true;
                }
                if (next.IndexOf(true) < 0) return hits;
                SkipAnyDepth(next);
                var swap = current;
                current = next;
                next = swap;
                if (i + 1 < segments.Length && current[count]) hits |= Hit.Ancestor;
            }
            if (current[count]) hits |= Hit.Exact;
            if (current[..count].IndexOf(true) >= 0) hits |= Hit.Prefix;
            return hits;

            // '**' may also match zero segments, so reachability skips past it.
            void SkipAnyDepth(Span<bool> states)
            {
                for (int pos = 0; pos < count; pos++)
                    if (states[pos] && _parts[pos].DoubleStar) states[pos + 1] = true;
            }
        }
    }

    private readonly struct Part
    {
        private static readonly char[] Wildcards = ['*', '?'];

        internal static readonly Part AnyDepth = new("**", doubleStar: true);

        private readonly string _text;

        internal Part(string text, bool doubleStar = false)
        {
            _text = text;
            DoubleStar = doubleStar;
            IsLiteral = !doubleStar && text.AsSpan().IndexOfAny(Wildcards) < 0;
        }

        internal bool DoubleStar { get; }
        internal bool IsLiteral { get; }

        internal bool Matches(string segment) =>
            IsLiteral ? string.Equals(_text, segment, Comparison) : Wildcard(segment);

        /// <summary>Greedy single-segment matcher: '?' takes one character, '*' takes a run; backtracks only to the last '*'.</summary>
        private bool Wildcard(string segment)
        {
            ReadOnlySpan<char> pattern = _text;
            int p = 0, s = 0, star = -1, mark = 0;
            while (s < segment.Length)
            {
                if (p < pattern.Length && pattern[p] == '?') { p++; s++; }
                else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = s; }
                else if (p < pattern.Length && SameChar(pattern[p], segment[s])) { p++; s++; }
                else if (star >= 0) { p = star + 1; s = ++mark; }
                else return false;
            }
            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }

        private static bool SameChar(char a, char b) =>
            a == b || Comparison == StringComparison.OrdinalIgnoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
    }
}
