using System.Text;
using FuFuReFS.Store;

/// <summary>
/// Declarative merge rule text checks: explicit parse/export round trips, order and first-match receipts,
/// limits and validation, and the guarantee that parsing never auto-loads files or binds or invokes an
/// external content callback. The caller owns <c>root</c>.
/// </summary>
internal static class MergePolicyChecks
{
    public static void Run(string root)
    {
        string basis = Directory.CreateDirectory(root).FullName;
        Console.WriteLine("INFO merge policy checks");
        ParseAndExport(basis);
        ValidationAndLimits(basis);
        MatchReceipts(basis);
        NoAutoLoadOrExecution(basis);
    }

    private static void ParseAndExport(string root)
    {
        string text = "\uFEFF# merge policy\r\n\r\n  # indented comment\r\n" +
            "docs/** => ours\r\n**/*.txt => Content-Merge\r\n** => conflict\r\n";
        var rules = MergeRules.Parse(text);
        Check(rules.Rules.Count == 3 &&
            rules.Rules.Select(r => r.Pattern).SequenceEqual(new[] { "docs/**", "**/*.txt", "**" }) &&
            rules.Rules.Select(r => r.Strategy).SequenceEqual(new[]
                { MergeStrategy.Ours, MergeStrategy.ContentMerge, MergeStrategy.Conflict }),
            "parse keeps rule order and lower-cases declarative strategies");
        Check(rules.ContentMerger == null,
            "parsed rules stay declarative without a content callback");
        const string canonical = "docs/** => ours\n**/*.txt => content-merge\n** => conflict\n";
        Check(rules.ExportText() == canonical && rules.ToText() == canonical,
            "export emits canonical one-line rules in the original order");
        var reparsed = MergeRules.Parse(rules.ExportText());
        Check(reparsed.Rules.SequenceEqual(rules.Rules) && reparsed.ExportText() == canonical,
            "export then parse preserves every rule and is stable on a second export");

        Check(MergeRules.Parse("").Rules.Count == 0 && MergeRules.Parse("  \n# only comment\r\n\n").Rules.Count == 0 &&
            MergeRules.Parse("\uFEFF").Rules.Count == 0 &&
            MergeRules.Parse("").ExportText() == string.Empty,
            "empty, comment-only and BOM-only texts parse to an empty table");

        string aliases = string.Join("\n", new[]
        {
            "a => ours", "b => theirs", "c => lww", "d => LastWriterWins",
            "e => content_merge", "f => regen", "g => CONFLICT", "h => merge",
            "i => regenerate", "j => last-writer-wins", "k => content-merge"
        }) + "\n";
        var aliasRules = MergeRules.Parse(aliases);
        Check(aliasRules.Rules.Select(r => r.Strategy).SequenceEqual(new[]
            {
                MergeStrategy.Ours, MergeStrategy.Theirs, MergeStrategy.LastWriterWins, MergeStrategy.LastWriterWins,
                MergeStrategy.ContentMerge, MergeStrategy.Regenerate, MergeStrategy.Conflict, MergeStrategy.ContentMerge,
                MergeStrategy.Regenerate, MergeStrategy.LastWriterWins, MergeStrategy.ContentMerge
            }),
            "strategy names and documented aliases are case and separator insensitive");
        Check(aliasRules.ExportText().Contains("c => last-writer-wins\n") &&
            aliasRules.ExportText().Contains("e => content-merge\n") &&
            aliasRules.ExportText().Contains("f => regenerate\n") &&
            aliasRules.ExportText().Contains("g => conflict\n"),
            "export uses canonical strategy names");

        var special = MergeRules.Parse(
            "dir with space/** => ours\n文件/** => theirs\nlogs/ => conflict\nwin\\dir/*.log => regenerate\na/**/b?.txt => content-merge\n");
        Check(special.Rules.Count == 5 &&
            special.Rules[0].Pattern == "dir with space/**" &&
            special.Rules[1].Pattern == "文件/**" &&
            special.Rules[2].Pattern == "logs/" &&
            special.Rules[3].Pattern == "win\\dir/*.log" &&
            special.Rules[4].Pattern == "a/**/b?.txt",
            "patterns with spaces, unicode, trailing directory separators, backslashes and globs keep their exact text");
        Check(MergeRules.Parse(special.ExportText()).Rules.SequenceEqual(special.Rules),
            "special patterns round-trip through canonical export");

        var empty = new MergeRules();
        Check(empty.ExportText() == string.Empty && empty.Rules.Count == 0,
            "an empty programmatic table exports as empty text");
        var programmatic = new MergeRules().Add("docs/**", MergeStrategy.Theirs).Add("**", MergeStrategy.Conflict);
        Check(programmatic.ExportText() == "docs/** => theirs\n** => conflict\n" &&
            MergeRules.Parse(programmatic.ExportText()).Rules.SequenceEqual(programmatic.Rules),
            "programmatic rules export and parse in table order");
        _ = root;
    }

    private static void ValidationAndLimits(string root)
    {
        void RejectInvalid(string label, string text, MergeRuleTextOptions? options = null)
        {
            var error = Capture(() => MergeRules.Parse(text, options));
            Check(error is InvalidDataException, label + (error == null ? " (no error)" :
                " (got " + error.GetType().Name + ": " + error.Message + ")"));
        }

        Check(Capture(() => MergeRules.Parse(null!)) is ArgumentNullException, "Parse rejects null text");
        Check(Capture(() => MergeRules.TryParse(null!, out _, out _)) is ArgumentNullException, "TryParse rejects null text");
        Check(MergeRules.TryParse("** => ours\n", out var successful, out var successError) &&
            successful is { Rules.Count: 1 } && successError == null,
            "TryParse returns parsed rules without error on valid text");
        Check(!MergeRules.TryParse("** ours\n", out var failed, out var failureError) && failed == null &&
            failureError is { Length: > 0 } && failureError.Contains("line 1", StringComparison.Ordinal),
            "TryParse reports malformed text without throwing");

        RejectInvalid("missing separator is rejected", "** ours\n");
        RejectInvalid("empty pattern is rejected", "=> ours\n");
        RejectInvalid("whitespace pattern is rejected", "   => ours\n");
        RejectInvalid("empty strategy is rejected", "** =>\n");
        RejectInvalid("unknown strategy is rejected", "** => sometimes\n");
        RejectInvalid("inline comments are rejected instead of silently appended", "** => ours # note\n");
        RejectInvalid("strategy tokens with inner whitespace are rejected", "** => content merge\n");
        RejectInvalid("multiple separators are rejected", "a => ours => theirs\n");
        RejectInvalid("traversal patterns are rejected", "../escape => ours\n");
        RejectInvalid("rooted patterns are rejected", "/absolute => ours\n");
        RejectInvalid("empty pattern segments are rejected", "a//b => ours\n");
        RejectInvalid("parent segments are rejected", "a/../b => ours\n");
        RejectInvalid("dot segments are rejected", "a/./b => ours\n");
        RejectInvalid("control characters in patterns are rejected", "bad\tname => ours\n");
        RejectInvalid("NUL in patterns is rejected", "bad\0name => ours\n");
        RejectInvalid("unknown directives are rejected", "!include other.rules\n");
        RejectInvalid("at-directives are rejected", "@import rules.txt\n");
        RejectInvalid("shell substitutions are rejected", "$(echo hi)\n");
        RejectInvalid("include statements are rejected", "include other.rules\n");
        RejectInvalid("import statements are rejected", "import rules.txt\n");
        RejectInvalid("load statements are rejected", "load rules.txt\n");
        RejectInvalid("exec statements are rejected", "exec calc.exe\n");
        RejectInvalid("command strategies cannot trigger execution", "** => exec(calc)\n");

        var directive = Capture(() => MergeRules.Parse("!include other.rules\n"));
        Check(directive is InvalidDataException data && data.Message.Contains("External directives are not supported", StringComparison.Ordinal),
            "external-style directives are rejected with an explicit message");

        RejectInvalid("MaxRules rejects excess rules", "a => ours\nb => theirs\nc => conflict\n",
            new MergeRuleTextOptions { MaxRules = 2 });
        RejectInvalid("MaxLineLength rejects a long rule line", "abcdef => ours\n",
            new MergeRuleTextOptions { MaxLineLength = 10 });
        Check(MergeRules.Parse("# " + new string('x', 80) + "\n** => ours\n",
            new MergeRuleTextOptions { MaxLineLength = 16 }).Rules.Count == 1,
            "MaxLineLength bounds rule lines while comments remain skippable");
        RejectInvalid("MaxPatternLength rejects a long pattern", "abcdef => ours\n",
            new MergeRuleTextOptions { MaxPatternLength = 5 });
        string unicode = "文件/** => ours\n";
        int unicodeBytes = Encoding.UTF8.GetByteCount(unicode);
        Check(MergeRules.Parse(unicode, new MergeRuleTextOptions { MaxTextBytes = unicodeBytes }).Rules.Count == 1,
            "MaxTextBytes accepts text exactly at the byte limit");
        RejectInvalid("MaxTextBytes rejects text over the byte limit", unicode,
            new MergeRuleTextOptions { MaxTextBytes = unicodeBytes - 1 });
        Check(MergeRules.Parse("").Rules.Count == 0 &&
            MergeRules.TryParse("a => ours\n", out _, out _, new MergeRuleTextOptions { MaxRules = 0 }) is false,
            "zero MaxRules allows only an empty table");
        Check(MergeRules.Parse("", new MergeRuleTextOptions { MaxTextBytes = 0 }).Rules.Count == 0,
            "zero MaxTextBytes allows empty text");
        Check(Capture(() => MergeRules.Parse("", new MergeRuleTextOptions { MaxRules = -1 })) is ArgumentOutOfRangeException &&
            Capture(() => MergeRules.Parse("", new MergeRuleTextOptions { MaxTextBytes = -1 })) is ArgumentOutOfRangeException &&
            Capture(() => MergeRules.Parse("", new MergeRuleTextOptions { MaxLineLength = 0 })) is ArgumentOutOfRangeException &&
            Capture(() => MergeRules.Parse("", new MergeRuleTextOptions { MaxPatternLength = 0 })) is ArgumentOutOfRangeException,
            "invalid rule text options raise ArgumentOutOfRangeException");
        Check(Capture(() => MergeRules.TryParse("", out _, out _, new MergeRuleTextOptions { MaxLineLength = 0 })) is ArgumentOutOfRangeException,
            "TryParse still rejects invalid options");

        void RejectExport(string label, MergeRules rules, MergeRuleTextOptions? options = null)
        {
            var error = Capture(() => rules.ExportText(options));
            Check(error is InvalidOperationException, label + (error == null ? " (no error)" :
                " (got " + error.GetType().Name + ": " + error.Message + ")"));
        }

        RejectExport("newline in a pattern is not exportable", new MergeRules().Add("bad\nname", MergeStrategy.Ours));
        RejectExport("carriage return in a pattern is not exportable", new MergeRules().Add("bad\rname", MergeStrategy.Ours));
        RejectExport("separator in a pattern is not exportable", new MergeRules().Add("a=>b", MergeStrategy.Ours));
        RejectExport("comment prefix in a pattern is not exportable", new MergeRules().Add("#hidden", MergeStrategy.Ours));
        RejectExport("leading whitespace in a pattern is not exportable", new MergeRules().Add(" leading", MergeStrategy.Ours));
        RejectExport("trailing whitespace in a pattern is not exportable", new MergeRules().Add("trailing ", MergeStrategy.Ours));
        RejectExport("control characters in a pattern are not exportable", new MergeRules().Add("bad\u0001name", MergeStrategy.Ours));
        RejectExport("export enforces MaxPatternLength", new MergeRules().Add("abcdef", MergeStrategy.Ours),
            new MergeRuleTextOptions { MaxPatternLength = 5 });
        RejectExport("export enforces MaxLineLength", new MergeRules().Add("abcdef", MergeStrategy.Ours),
            new MergeRuleTextOptions { MaxLineLength = 10 });
        RejectExport("export enforces MaxRules",
            new MergeRules().Add("a", MergeStrategy.Ours).Add("b", MergeStrategy.Theirs),
            new MergeRuleTextOptions { MaxRules = 1 });
        RejectExport("export enforces MaxTextBytes", new MergeRules().Add("abcdef", MergeStrategy.Ours),
            new MergeRuleTextOptions { MaxTextBytes = 4 });
        _ = root;
    }

    private static void MatchReceipts(string root)
    {
        var rules = MergeRules.Parse("docs/** => ours\n**/*.txt => content-merge\n** => conflict\n");
        var docs = rules.MatchWithReceipt("docs/a.txt");
        Check(docs.Matched && docs.RuleIndex == 0 && docs.Pattern == "docs/**" &&
            docs.Strategy == MergeStrategy.Ours && docs.EvaluatedRules == 1 && docs.TotalRules == 3 &&
            docs.RelativePath == "docs/a.txt" && rules.Match("docs/a.txt") == MergeStrategy.Ours,
            "receipt reports the first overlapping rule and stops after evaluating it");
        var source = rules.MatchWithReceipt("src/a.txt");
        Check(source.Matched && source.RuleIndex == 1 && source.Pattern == "**/*.txt" &&
            source.Strategy == MergeStrategy.ContentMerge && source.EvaluatedRules == 2 && source.TotalRules == 3 &&
            rules.Match("src/a.txt") == MergeStrategy.ContentMerge,
            "a later overlapping rule never overrides the first matching rule");
        var fallback = rules.MatchWithReceipt("bin/app.exe");
        Check(fallback.Matched && fallback.RuleIndex == 2 && fallback.Pattern == "**" &&
            fallback.Strategy == MergeStrategy.Conflict && fallback.EvaluatedRules == 3 &&
            rules.Match("bin/app.exe") == MergeStrategy.Conflict,
            "receipt falls through to the first later rule that matches");

        var directory = MergeRules.Parse("docs => theirs\n** => conflict\n");
        var subtree = directory.MatchWithReceipt(Path.Combine("docs", "sub", "file.md"));
        Check(subtree.Matched && subtree.RuleIndex == 0 && subtree.Pattern == "docs" &&
            subtree.Strategy == MergeStrategy.Theirs && subtree.EvaluatedRules == 1 &&
            directory.Match(Path.Combine("docs", "sub", "file.md")) == MergeStrategy.Theirs,
            "directory rules cover their subtree and the first rule wins");

        var specificity = MergeRules.Parse("** => conflict\ndocs/** => ours\n");
        var firstWins = specificity.MatchWithReceipt("docs/a.txt");
        Check(firstWins.Matched && firstWins.RuleIndex == 0 && firstWins.Pattern == "**" &&
            firstWins.Strategy == MergeStrategy.Conflict && firstWins.EvaluatedRules == 1,
            "rule order, not pattern specificity, decides the winner");
        var duplicate = MergeRules.Parse("*.txt => ours\n*.txt => theirs\n");
        var duplicateReceipt = duplicate.MatchWithReceipt("a.txt");
        Check(duplicateReceipt.RuleIndex == 0 && duplicateReceipt.Pattern == "*.txt" &&
            duplicateReceipt.Strategy == MergeStrategy.Ours && duplicateReceipt.EvaluatedRules == 1 &&
            duplicate.Match("a.txt") == MergeStrategy.Ours,
            "duplicate patterns keep the earliest rule as the only winner");

        var onlyDocs = MergeRules.Parse("docs/** => ours\n");
        var miss = onlyDocs.MatchWithReceipt("src/a.txt");
        Check(!miss.Matched && miss.RuleIndex == -1 && miss.Pattern == null && miss.Strategy == null &&
            miss.EvaluatedRules == 1 && miss.TotalRules == 1 && onlyDocs.Match("src/a.txt") == null,
            "a miss reports every rule evaluated and no strategy");
        var emptyReceipt = new MergeRules().MatchWithReceipt("src/a.txt");
        Check(!emptyReceipt.Matched && emptyReceipt.RuleIndex == -1 && emptyReceipt.EvaluatedRules == 0 &&
            emptyReceipt.TotalRules == 0,
            "an empty table reports a zero-evaluation miss");

        string[] paths =
        [
            "docs/a.txt", "src/a.txt", "bin/app.exe", Path.Combine("docs", "sub", "x.md"),
            "README", "other/x.txt"
        ];
        Check(paths.All(p => rules.Match(p) == rules.MatchWithReceipt(p).Strategy && onlyDocs.Match(p) == onlyDocs.MatchWithReceipt(p).Strategy),
            "Match and MatchWithReceipt always agree on every tested path");
        Check(Capture(() => rules.MatchWithReceipt("")) is ArgumentException &&
            Capture(() => rules.MatchWithReceipt("../escape")) is ArgumentException &&
            Capture(() => rules.MatchWithReceipt("/rooted")) is ArgumentException,
            "receipt matching validates relative paths");
        _ = root;
    }

    private static void NoAutoLoadOrExecution(string root)
    {
        // An existing file with rule-looking content must never be loaded implicitly.
        File.WriteAllText(Path.Combine(root, "external.rules"), "** => theirs\n");
        var fresh = new MergeRules();
        Check(fresh.Rules.Count == 0 && fresh.Match("any.txt") == null && fresh.ExportText() == string.Empty,
            "constructing or matching a rule table never auto-loads files from disk");
        Check(MergeRules.Parse("").Rules.Count == 0,
            "parsing empty text ignores any rule-looking files in the current directory");

        var content = MergeRules.Parse("** => content-merge\n");
        Check(content.ContentMerger == null,
            "parsing ContentMerge rules does not bind an external content merger");
        var input = new MergeInput("a.txt", new MemoryStream(), new MemoryStream(),
            new MemoryStream(), new MemoryStream());
        Check(Capture(() => content.MergeContent(input)) is InvalidOperationException,
            "a parsed ContentMerge rule cannot invoke a merger because no callback is attached");

        bool ran = false;
        var withCallback = new MergeRules().Add("**", MergeStrategy.ContentMerge);
        withCallback.ContentMerger = _ => { ran = true; return MergeOutput.Written; };
        string exported = withCallback.ExportText();
        var parsed = MergeRules.Parse(exported);
        Check(exported == "** => content-merge\n" && !ran && parsed.ContentMerger == null &&
            parsed.Rules.SequenceEqual(withCallback.Rules),
            "export omits callbacks and parsing never runs or attaches external code");
        Check(Capture(() => parsed.MergeContent(input)) is InvalidOperationException && !ran,
            "exporting and reparsing a rule table leaves executable behavior behind");
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("MergePolicyChecks: " + label);
        Console.WriteLine("PASS merge policy: " + label);
    }

    private static Exception? Capture(Action action)
    {
        try { action(); return null; }
        catch (Exception error) { return error; }
    }
}
