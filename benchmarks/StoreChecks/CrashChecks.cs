using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace FuFuReFS.Store.Checks;

/// <summary>Starts a child publisher, kills it mid-flight, then inspects Head, content atomicity and recovery.</summary>
internal static class CrashChecks
{
    private const int RecoveryVersion = -1;

    public static void Run(string parent, Options options, Report report)
    {
        const string command = "crash";
        options.Allow("files", "trials", "delay", "keep");
        int files = options.Positive("files", 16, 1000);
        int trials = options.Positive("trials", 2, 20);
        int delay = options.Positive("delay", 200, 60000);
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        for (int trial = 0; trial < trials; trial++)
        {
            string label = "t" + trial.ToString(CultureInfo.InvariantCulture);
            string trialRoot = sandbox.CreatedDirectory("trial-" + trial.ToString(CultureInfo.InvariantCulture));
            string source = Path.Combine(trialRoot, "source");
            Data.Seed(source, files);
            string storeRoot = Path.Combine(trialRoot, "store");
            string ready = Path.Combine(trialRoot, "ready.flag");
            var arguments = new[]
            {
                "__publish-child", storeRoot, source, "crash",
                files.ToString(CultureInfo.InvariantCulture), ready,
            };
            var child = StartChild(arguments, out StringBuilder output, out StringBuilder error);
            bool suspect = false;
            try
            {
                if (!WaitForReady(child, ready, TimeSpan.FromSeconds(30)))
                {
                    if (!child.HasExited) Kill(child);
                    child.WaitForExit(5000);
                    Thread.Sleep(50);
                    report.Check(command, label + "-ready", false,
                        "child did not initialize; exited=" + child.HasExited.ToString(CultureInfo.InvariantCulture) +
                        "; stderr=" + Snapshot(error) + "; stdout=" + Snapshot(output));
                    sandbox.Keep = true;
                    return;
                }
                int wait = delay + trial * 150;
                Thread.Sleep(wait);
                bool alive = !child.HasExited;
                if (alive) Kill(child);
                if (!child.WaitForExit(5000))
                {
                    report.Check(command, label + "-exit", false, "child did not exit after Kill");
                    sandbox.Keep = true;
                    return;
                }
                Thread.Sleep(50);
                suspect = !alive;
                report.Check(command, label + "-alive", alive,
                    "killDelayMs=" + wait.ToString(CultureInfo.InvariantCulture) +
                    "; exitCode=" + (child.HasExited ? child.ExitCode.ToString(CultureInfo.InvariantCulture) : "running") +
                    "; stderr=" + Snapshot(error));
            }
            finally
            {
                child.Dispose();
            }
            try
            {
                Inspect(storeRoot, trialRoot, files, label, report, command);
            }
            catch (Exception exception)
            {
                suspect = true;
                report.Check(command, label + "-inspect", false, exception.GetType().Name + ": " + exception.Message);
            }
            if (suspect)
            {
                report.Info(command, label + "-suspect", "child ended before the kill or verification threw; root kept");
                sandbox.Keep = true;
            }
        }
        sandbox.Complete = true;
    }

    private static void Inspect(string storeRoot, string trialRoot, int files, string label, Report report, string command)
    {
        var store = SnapshotStore.Open(storeRoot);
        try
        {
            GenerationId head;
            try
            {
                head = store.Head("crash");
            }
            catch (Exception exception)
            {
                report.Check(command, label + "-head", false, exception.GetType().Name + ": " + exception.Message);
                return;
            }
            report.Check(command, label + "-head", head.ToString().Length > 0, head.ToString());
            bool manifestOk;
            try
            {
                manifestOk = store.Manifest(head) != null;
            }
            catch (Exception exception)
            {
                manifestOk = false;
                report.Info(command, label + "-manifest-error", exception.GetType().Name + ": " + exception.Message);
            }
            report.Check(command, label + "-manifest", manifestOk, head.ToString());

            var versions = new List<int>();
            var contentErrors = new List<string>();
            for (int index = 0; index < files; index++)
            {
                if (!Verify.Read(store, head, Data.Relative(index), out string text))
                {
                    contentErrors.Add("f" + index.ToString(CultureInfo.InvariantCulture) + ":" + text);
                    continue;
                }
                if (!Data.TryParse(text, index, out int version))
                {
                    contentErrors.Add("f" + index.ToString(CultureInfo.InvariantCulture) + ": malformed");
                    continue;
                }
                versions.Add(version);
            }
            report.Check(command, label + "-content", contentErrors.Count == 0, string.Join(';', contentErrors));
            int distinct = versions.Distinct().Count();
            report.Check(command, label + "-atomic", contentErrors.Count == 0 && versions.Count == files && distinct == 1,
                "files=" + versions.Count.ToString(CultureInfo.InvariantCulture) +
                "; versions=" + (versions.Count == 0
                    ? "-"
                    : versions.Min().ToString(CultureInfo.InvariantCulture) + ".." + versions.Max().ToString(CultureInfo.InvariantCulture)) +
                "; distinct=" + distinct.ToString(CultureInfo.InvariantCulture));

            var recovery = store.Fork("crash", Path.Combine(trialRoot, "recovery"));
            try
            {
                Data.Write(recovery.Root, 0, RecoveryVersion);
                recovery.Checkpoint();
                var expected = store.Head("crash");
                var result = store.Publish(recovery, "crash", expected);
                report.Check(command, label + "-recovery", result.Published && result.Head != expected,
                    "published=" + result.Published.ToString(CultureInfo.InvariantCulture) + "; head=" + result.Head);
            }
            finally
            {
                string cleanup = Workspaces.Close(recovery, true);
                if (cleanup.Length > 0) report.Check(command, label + "-recovery-cleanup", false, cleanup);
            }

            store.CollectGarbage();
            var afterGc = store.Head("crash");
            report.Check(command, label + "-gc-head", afterGc.ToString().Length > 0, afterGc.ToString());
            report.Check(command, label + "-gc-manifest", store.Manifest(afterGc) != null);
            int baseVersion = versions.Count > 0 ? versions[0] : 0;
            string gcErrors = Verify.Generation(store, afterGc, files, index => index == 0 ? RecoveryVersion : baseVersion);
            report.Check(command, label + "-gc-content", gcErrors.Length == 0, gcErrors);
        }
        finally
        {
            string release = StoreRelease.Release(store);
            if (release.Length > 0) report.Check(command, label + "-store-release", false, release);
        }
    }

    private static Process StartChild(string[] arguments, out StringBuilder output, out StringBuilder error)
    {
        var child = new Process { StartInfo = Self.ChildInfo(arguments) };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        child.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
        child.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
        child.Start();
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        output = stdout;
        error = stderr;
        return child;
    }

    private static bool WaitForReady(Process child, string ready, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (File.Exists(ready)) return true;
            if (child.HasExited) return false;
            Thread.Sleep(10);
        }
        return File.Exists(ready);
    }

    private static void Kill(Process child)
    {
        try
        {
            child.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string Snapshot(StringBuilder builder)
    {
        lock (builder)
        {
            string text = builder.ToString().Trim();
            return text.Length <= 400 ? text : text[^400..];
        }
    }
}
