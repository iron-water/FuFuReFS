using System.Diagnostics;
using System.Text;

// W2 only. A single non-interactive process accepts decimal sequence numbers, never script text.
// One ack per closed append lets the parent checkpoint and publish before the next write.
internal sealed class CycleShell : IDisposable
{
    private readonly Process process;
    private readonly ProcessJob? job;
    private readonly Task<string> errors;

    internal CycleShell(string executable, string cwd, bool powershell)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = !ProcessJob.CanShareConsole,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false)
        };
        foreach (string key in new[] { "BASH_ENV", "ENV", "CDPATH", "SHELLOPTS", "BASHOPTS" }) start.Environment.Remove(key);
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("BASH_FUNC_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        if (powershell)
        {
            foreach (var opt in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command" }) start.ArgumentList.Add(opt);
            start.ArgumentList.Add("""
                $ErrorActionPreference = 'Stop'
                while ($null -ne ($i = [Console]::ReadLine())) {
                    [IO.File]::AppendAllText('d000/f001.py', "cycle $i`n")
                    [Console]::WriteLine($i)
                }
                """);
        }
        else
        {
            foreach (var opt in new[] { "--noprofile", "--norc", "-c" }) start.ArgumentList.Add(opt);
            start.ArgumentList.Add("while IFS= read -r i; do echo \"cycle $i\" >> d000/f001.py || exit 1; echo \"$i\"; done");
        }
        process = Process.Start(start)!;
        job = ProcessJob.TryAttach(process);
        errors = process.StandardError.ReadToEndAsync();
        process.StandardInput.NewLine = "\n";
    }

    internal ShellRun Append(int i, int last, long begin, double budget)
    {
        long t = i == 1 ? begin : Stopwatch.GetTimestamp();
        TimeSpan Left()
        {
            var left = TimeSpan.FromSeconds(budget) - Stopwatch.GetElapsedTime(begin);
            return left > TimeSpan.Zero ? left : throw new TimeoutException("W2 exceeded its budget");
        }
        process.StandardInput.WriteLine(i);
        process.StandardInput.Flush();
        string? ack = process.StandardOutput.ReadLineAsync().WaitAsync(Left()).GetAwaiter().GetResult();
        if (ack != i.ToString()) throw new IOException("Invalid W2 acknowledgement: " + ack);
        if (i == last)
        {
            process.StandardInput.Close();
            process.WaitForExitAsync().WaitAsync(Left()).GetAwaiter().GetResult();
            var stderr = errors.WaitAsync(Left()).GetAwaiter().GetResult();
            if (process.ExitCode != 0 || stderr.Length != 0) throw new IOException("W2 shell failed: " + stderr);
        }
        return new(Stopwatch.GetElapsedTime(t).TotalMilliseconds, "", "");
    }

    public void Dispose()
    {
        try
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); }
        }
        finally { job?.Dispose(); process.Dispose(); }
    }
}
