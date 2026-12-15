// A separate Windows diagnostic. Preserve the reviewed fixture, command count, publication
// boundaries and before/after byte oracle. Read-only Unix pipelines have no direct equivalent.
internal static class PowerShellWorkloads
{
    internal static string Executable()
    {
        string exe = Environment.GetEnvironmentVariable("PAIR_PWSH") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        if (!Path.IsPathFullyQualified(exe) || !File.Exists(exe) || System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileMajorPart != 7)
            throw new ArgumentException("Set PAIR_PWSH to an absolute PowerShell 7 executable path");
        return exe;
    }

    internal static bool Supports(string name) => name is "T4" or "T5" or "T6" or "N1" or "N2" or "N3" or
        "E1" or "E2" or "E3" or "E4" or "E5" or "W2";

    internal static string Translate(Workload job, int cycle) => job.Case switch
    {
        "T4" => "foreach ($i in 0..9) { [IO.File]::AppendAllText(('d0/f' + $i), \"x`n\") }",
        "T5" => Python(job.Command),
        "T6" => "foreach ($p in [IO.Directory]::EnumerateFiles('.', '*', 'AllDirectories')) { [IO.File]::Delete($p) }",
        "N1" => "[IO.Directory]::Move('tree', 'tree2')",
        "N2" => "[IO.Directory]::Delete('tree', $true)",
        "N3" => "[void][IO.Directory]::CreateDirectory('" + Deep + "'); [IO.File]::WriteAllBytes('" + Deep + "/leaf.bin', [byte[]]::new(4096))",
        "W2" => $"[IO.File]::AppendAllText('d000/f001.py', \"cycle {cycle}`n\")",
        "E1" => Edit("$f.Position = $f.Length / 2; $f.Write([IO.File]::ReadAllBytes('patch'))"),
        "E2" => Edit("$f.Position = $f.Length; $f.Write([IO.File]::ReadAllBytes('patch'))"),
        "E5" => Edit("$f.SetLength($f.Length - 4096)"),
        "E3" or "E4" => Rewrite(job.Case == "E3"),
        _ => throw new ArgumentException(job.Case)
    };

    private static readonly string Deep = string.Join('/', Enumerable.Range(1, 50).Select(i => "p" + i));

    private static string Python(string reviewed)
    {
        const string prefix = "python3 -c '";
        if (!reviewed.StartsWith(prefix, StringComparison.Ordinal) || !reviewed.EndsWith('\'')) throw new InvalidDataException();
        string body = reviewed[prefix.Length..^1].Replace("'\"'\"'", "'");
        return "python.exe -c '" + body.Replace("'", "''") + "'";
    }

    private static string Edit(string action) => " $f=[IO.File]::OpenWrite('big'); try { " + action + " } finally { $f.Dispose() }";

    private static string Rewrite(bool insert) => $$"""
        $src = [IO.File]::OpenRead('big')
        try {
            $dst = [IO.File]::Create('big.tmp')
            try {
                $buffer = [byte[]]::new(1048576)
                $left = $src.Length / 2
                while ($left -gt 0) {
                    $n = [Math]::Min([int]$left, $buffer.Length)
                    $src.ReadExactly($buffer, 0, $n)
                    $dst.Write($buffer, 0, $n)
                    $left -= $n
                }
                {{(insert ? "$dst.Write([IO.File]::ReadAllBytes('patch'))" : "$src.Position += 4096")}}
                $src.CopyTo($dst)
            } finally { $dst.Dispose() }
        } finally { $src.Dispose() }
        [IO.File]::Move('big.tmp', 'big', $true)
        """;
}
