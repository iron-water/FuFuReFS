using System.Text;

namespace FuFuReFS.Store;

/// <summary>Bounds for explicitly parsed or exported declarative merge rule text. Rule lines are
/// bounded in characters, total text in strict UTF-8 bytes, and the table in rule count; nothing here
/// reads files, environment variables, assemblies or processes.</summary>
public sealed record MergeRuleTextOptions
{
    /// <summary>Default total UTF-8 byte bound for one rule text.</summary>
    public const int DefaultMaxTextBytes = 1 << 20;
    /// <summary>Default maximum number of rules in one table.</summary>
    public const int DefaultMaxRules = 4096;
    /// <summary>Default maximum characters of one rule line without its line terminator.</summary>
    public const int DefaultMaxLineLength = 1024;
    /// <summary>Default maximum characters of one path pattern.</summary>
    public const int DefaultMaxPatternLength = 512;

    /// <summary>Maximum strict UTF-8 bytes accepted for the whole rule text. Zero allows only empty text.</summary>
    public int MaxTextBytes { get; init; } = DefaultMaxTextBytes;
    /// <summary>Maximum number of rule lines. Comments and blank lines do not count. Zero allows none.</summary>
    public int MaxRules { get; init; } = DefaultMaxRules;
    /// <summary>Maximum characters of one rule line, excluding its CR/LF terminator. Must be positive.</summary>
    public int MaxLineLength { get; init; } = DefaultMaxLineLength;
    /// <summary>Maximum characters of one path pattern. Must be positive.</summary>
    public int MaxPatternLength { get; init; } = DefaultMaxPatternLength;
}

/// <summary>Structured receipt of the first rule matching one path, as proven by
/// <see cref="MergeRules.MatchWithReceipt"/>. EvaluatedRules counts every rule inspected, proving that
/// no later rule could win after the first match; RuleIndex is -1 when no rule matched.</summary>
public sealed record MergeRuleMatchReceipt
{
    public required string RelativePath { get; init; }
    public required bool Matched { get; init; }
    /// <summary>Zero-based index of the winning rule in rule-table order, or -1 when none matched.</summary>
    public int RuleIndex { get; init; } = -1;
    /// <summary>Pattern of the winning rule, or null when no rule matched.</summary>
    public string? Pattern { get; init; }
    /// <summary>Strategy of the winning rule, or null when no rule matched.</summary>
    public MergeStrategy? Strategy { get; init; }
    /// <summary>Number of rules evaluated before stopping: RuleIndex + 1 on a match, or all rules otherwise.</summary>
    public int EvaluatedRules { get; init; }
    /// <summary>Total rules in the table when the receipt was produced.</summary>
    public int TotalRules { get; init; }
}

/// <summary>
/// Explicit declarative text form for merge rules. Text is supplied by the caller; parsing never
/// auto-loads a policy file or executes external code. Each non-blank, non-comment line is
/// <c>pattern =&gt; strategy</c> in order, so the first matching line remains the only match.
/// Parsing produces rules only: ContentMerger stays null and nothing is invoked.
/// </summary>
public sealed partial class MergeRules
{
    /// <summary>Parse explicitly supplied rule text. Blank lines and lines whose first non-whitespace
    /// character is '#' are ignored. Rule order is preserved exactly so the first matching rule stays
    /// first. Invalid syntax, unknown strategies, invalid patterns, external-style directives and any
    /// configured length/count bound raise InvalidDataException.</summary>
    public static MergeRules Parse(string text, MergeRuleTextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= new();
        ValidateRuleTextOptions(options);
        int bytes;
        try { bytes = SnapshotStore.StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException e) { throw new InvalidDataException("Rule text contains an invalid UTF-16 string.", e); }
        if (bytes > options.MaxTextBytes)
            throw new InvalidDataException("Rule text exceeds MaxTextBytes (" + options.MaxTextBytes + ").");
        ReadOnlySpan<char> span = text;
        if (span.Length > 0 && span[0] == '\uFEFF') span = span[1..];
        var result = new MergeRules();
        int at = 0, lineNumber = 1;
        while (at < span.Length)
        {
            int start = at;
            while (at < span.Length && span[at] is not ('\r' or '\n')) at++;
            var line = span[start..at];
            if (at < span.Length)
            {
                char terminator = span[at++];
                if (terminator == '\r' && at < span.Length && span[at] == '\n') at++;
            }
            ParseRuleLine(line, lineNumber++, result, options);
        }
        return result;
    }

    /// <summary>Non-throwing counterpart of <see cref="Parse"/>. Malformed text returns false with a
    /// diagnostic; invalid options still raise ArgumentOutOfRangeException.</summary>
    public static bool TryParse(string text, out MergeRules? rules, out string? error, MergeRuleTextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        options ??= new();
        ValidateRuleTextOptions(options);
        try
        {
            rules = Parse(text, options);
            error = null;
            return true;
        }
        catch (InvalidDataException exception)
        {
            rules = null;
            error = exception.Message;
            return false;
        }
    }

    /// <summary>Export this table as canonical, order-preserving rule text: one
    /// <c>pattern =&gt; strategy</c> line per rule followed by '\n'. Comments are not retained; empty
    /// tables export as an empty string. The callback ContentMerger and audit metadata are never
    /// emitted. Rules whose pattern cannot be represented safely or that exceed the supplied bounds
    /// raise InvalidOperationException rather than producing text that would parse back differently.</summary>
    public string ExportText(MergeRuleTextOptions? options = null)
    {
        options ??= new();
        ValidateRuleTextOptions(options);
        if (rules.Count > options.MaxRules)
            throw new InvalidOperationException("Rule table exceeds MaxRules (" + options.MaxRules + ").");
        var output = new StringBuilder();
        int totalBytes = 0;
        for (int index = 0; index < rules.Count; index++)
        {
            var rule = rules[index];
            if (!Enum.IsDefined(rule.Strategy))
                throw new InvalidOperationException("Rule " + index + " has an unknown merge strategy.");
            string pattern = rule.Pattern;
            ValidateExportPattern(pattern, index, options);
            string strategy = StrategyText(rule.Strategy);
            string line = pattern + " => " + strategy;
            if (line.Length > options.MaxLineLength)
                throw new InvalidOperationException("Rule " + index + " exceeds MaxLineLength (" + options.MaxLineLength + ").");
            int lineBytes;
            try { lineBytes = SnapshotStore.StrictUtf8.GetByteCount(line) + 1; }
            catch (EncoderFallbackException e) { throw new InvalidOperationException("Rule " + index + " cannot be encoded as UTF-8.", e); }
            if (totalBytes + lineBytes > options.MaxTextBytes)
                throw new InvalidOperationException("Rule table exceeds MaxTextBytes (" + options.MaxTextBytes + ").");
            totalBytes += lineBytes;
            output.Append(line).Append('\n');
        }
        return output.ToString();
    }

    /// <summary>Alias of <see cref="ExportText"/> for callers that name rule export as conversion to text.</summary>
    public string ToText(MergeRuleTextOptions? options = null) => ExportText(options);

    /// <summary>Return the first matching rule as a receipt. Rules are inspected in table order and
    /// evaluation stops at the first match, even when later rules would also match. The existing
    /// <see cref="Match"/> result always equals Strategy here; Matched is false with RuleIndex -1 when
    /// no rule matches.</summary>
    public MergeRuleMatchReceipt MatchWithReceipt(string relativePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var segments = PathPattern.Split(relativePath, nameof(relativePath));
        for (int index = 0; index < patterns.Count; index++)
        {
            if (!patterns[index].Matches(segments)) continue;
            var rule = rules[index];
            return new MergeRuleMatchReceipt
            {
                RelativePath = relativePath,
                Matched = true,
                RuleIndex = index,
                Pattern = rule.Pattern,
                Strategy = rule.Strategy,
                EvaluatedRules = index + 1,
                TotalRules = rules.Count
            };
        }
        return new MergeRuleMatchReceipt
        {
            RelativePath = relativePath,
            Matched = false,
            RuleIndex = -1,
            EvaluatedRules = rules.Count,
            TotalRules = rules.Count
        };
    }

    private static void ParseRuleLine(ReadOnlySpan<char> line, int lineNumber, MergeRules target, MergeRuleTextOptions options)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#') return;
        if (line.Length > options.MaxLineLength)
            throw new InvalidDataException("Rule line " + lineNumber + " exceeds MaxLineLength (" + options.MaxLineLength + ").");
        string ruleLine = trimmed.ToString();
        int arrow = ruleLine.IndexOf("=>", StringComparison.Ordinal);
        if (arrow < 0)
        {
            if (LooksLikeExternalDirective(ruleLine))
                throw new InvalidDataException("External directives are not supported at rule line " + lineNumber + ".");
            throw new InvalidDataException("Expected 'pattern => strategy' at rule line " + lineNumber + ".");
        }
        if (ruleLine.IndexOf("=>", arrow + 2, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException("Multiple '=>' separators at rule line " + lineNumber + ".");
        string pattern = ruleLine[..arrow].Trim();
        string strategyToken = ruleLine[(arrow + 2)..].Trim();
        if (pattern.Length == 0)
            throw new InvalidDataException("Empty rule pattern at rule line " + lineNumber + ".");
        if (pattern.Length > options.MaxPatternLength)
            throw new InvalidDataException("Rule pattern at line " + lineNumber + " exceeds MaxPatternLength (" + options.MaxPatternLength + ").");
        foreach (char c in pattern)
            if (c < 0x20 || c == 0x7F)
                throw new InvalidDataException("Rule pattern at line " + lineNumber + " contains control characters.");
        if (strategyToken.Length == 0)
            throw new InvalidDataException("Missing merge strategy at rule line " + lineNumber + ".");
        var strategy = ParseStrategy(strategyToken, lineNumber);
        if (target.rules.Count >= options.MaxRules)
            throw new InvalidDataException("Rule text exceeds MaxRules (" + options.MaxRules + ").");
        try { target.Add(pattern, strategy); }
        catch (ArgumentException e)
        { throw new InvalidDataException("Invalid rule pattern at line " + lineNumber + ": " + e.Message, e); }
    }

    private static MergeStrategy ParseStrategy(string token, int lineNumber)
    {
        string key = token.ToLowerInvariant();
        if (key.Contains(' ') || key.Contains('\t'))
            throw new InvalidDataException("Unknown merge strategy '" + token + "' at rule line " + lineNumber + ".");
        key = key.Replace("-", string.Empty).Replace("_", string.Empty);
        return key switch
        {
            "ours" => MergeStrategy.Ours,
            "theirs" => MergeStrategy.Theirs,
            "lastwriterwins" or "lww" => MergeStrategy.LastWriterWins,
            "contentmerge" or "merge" => MergeStrategy.ContentMerge,
            "regenerate" or "regen" => MergeStrategy.Regenerate,
            "conflict" => MergeStrategy.Conflict,
            _ => throw new InvalidDataException("Unknown merge strategy '" + token + "' at rule line " + lineNumber + ".")
        };
    }

    private static string StrategyText(MergeStrategy strategy) => strategy switch
    {
        MergeStrategy.Ours => "ours",
        MergeStrategy.Theirs => "theirs",
        MergeStrategy.LastWriterWins => "last-writer-wins",
        MergeStrategy.ContentMerge => "content-merge",
        MergeStrategy.Regenerate => "regenerate",
        MergeStrategy.Conflict => "conflict",
        _ => throw new InvalidOperationException("Unknown merge strategy: " + strategy)
    };

    private static bool LooksLikeExternalDirective(string line)
    {
        if (line.Length == 0) return false;
        if (line[0] is '!' or '@' or '$' or '`') return true;
        int end = 0;
        while (end < line.Length && !char.IsWhiteSpace(line[end])) end++;
        string word = line[..end];
        return word.Equals("include", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("import", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("load", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("source", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("exec", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("run", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("shell", StringComparison.OrdinalIgnoreCase) ||
            word.Equals("command", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateExportPattern(string pattern, int index, MergeRuleTextOptions options)
    {
        if (pattern.Length == 0 || pattern.Length > options.MaxPatternLength)
            throw new InvalidOperationException("Rule " + index + " pattern length is outside 1.." + options.MaxPatternLength + ".");
        if (!string.Equals(pattern, pattern.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("Rule " + index + " pattern has leading or trailing whitespace and is not representable.");
        if (pattern[0] == '#')
            throw new InvalidOperationException("Rule " + index + " pattern starting with '#' is not representable.");
        if (pattern.Contains("=>", StringComparison.Ordinal))
            throw new InvalidOperationException("Rule " + index + " pattern contains the rule separator '=>'.");
        foreach (char c in pattern)
            if (c < 0x20 || c == 0x7F)
                throw new InvalidOperationException("Rule " + index + " pattern contains control characters.");
    }

    private static void ValidateRuleTextOptions(MergeRuleTextOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxTextBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRules);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxLineLength, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPatternLength, 1);
    }
}
