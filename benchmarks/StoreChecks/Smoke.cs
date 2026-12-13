using System.Globalization;

namespace FuFuReFS.Store.Checks;

/// <summary>Smallest round trip: initialize, fork, checkpoint, reopen, publish, reject stale, restore, GC, reopen store.</summary>
internal static class Smoke
{
    public static void Run(string parent, Options options, Report report)
    {
        const string command = "smoke";
        options.Allow("files", "keep");
        int files = options.Positive("files", 8, 2000);
        using var sandbox = Sandbox.Create(parent, command, options.Flag("keep"));
        string source = sandbox.CreatedDirectory("source");
        Data.Seed(source, files);
        var store = SnapshotStore.Open(sandbox.PathOf("store"));
        bool released = false;
        try
        {
            var initial = store.Initialize("main", source);
            report.Check(command, "initialize", initial.ToString().Length > 0, initial.ToString());
            report.Check(command, "head-initial", store.Head("main") == initial, store.Head("main").ToString());
            var manifest = store.Manifest(initial);
            report.Check(command, "manifest-initial", manifest.FileCount == files,
                "files=" + manifest.FileCount.ToString(CultureInfo.InvariantCulture) +
                "; entries=" + manifest.Entries.Count.ToString(CultureInfo.InvariantCulture));

            var workspace = store.Fork("main", sandbox.PathOf("ws-1"));
            report.Check(command, "fork-base", workspace.Base == initial, workspace.Base.ToString());
            report.Check(command, "fork-root", Directory.Exists(workspace.Root), workspace.Root);
            Data.Write(workspace.Root, 0, 1);
            File.WriteAllText(Path.Combine(workspace.Root, "added.txt"), "added\n");
            var checkpoint = workspace.Checkpoint();
            var checkpointId = checkpoint.Id;
            report.Check(command, "checkpoint", checkpointId != initial,
                checkpointId.ToString() + "; changed=" + checkpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture) +
                "; incremental=" + checkpoint.Incremental);
            int diffs = workspace.Diff(workspace.Base, checkpointId).Count;
            report.Check(command, "diff", diffs >= 1, "changes=" + diffs.ToString(CultureInfo.InvariantCulture));
            string workspaceRoot = workspace.Root;
            string leaseRelease = StoreRelease.Release(workspace);
            report.Check(command, "lease-release", leaseRelease.Length == 0, leaseRelease);

            var reopened = store.OpenWorkspace(workspaceRoot);
            report.Check(command, "open-workspace", reopened.Current == checkpointId, "current=" + reopened.Current);
            string openErrors = Verify.RootTree(workspaceRoot, files, index => index == 0 ? 1 : 0);
            report.Check(command, "open-content", openErrors.Length == 0, openErrors);
            report.Check(command, "open-added", File.Exists(Path.Combine(workspaceRoot, "added.txt")));

            var expectedHead = store.Head("main");
            var published = store.Publish(reopened, "main", expectedHead);
            var newHead = store.Head("main");
            report.Check(command, "publish", published.Published, "head=" + published.Head);
            report.Check(command, "head-advanced", published.Published && newHead == published.Head && newHead != expectedHead,
                "head=" + newHead + "; result=" + published.Head + "; old=" + expectedHead);

            bool stalePublished;
            string staleDetail;
            try
            {
                var stale = store.Publish(reopened, "main", expectedHead);
                stalePublished = stale.Published;
                staleDetail = "published=" + stale.Published + "; head=" + stale.Head;
            }
            catch (Exception exception)
            {
                stalePublished = false;
                staleDetail = exception.GetType().Name + ": " + exception.Message;
            }
            report.Check(command, "stale-rejected", !stalePublished, staleDetail);
            var stableHead = store.Head("main");
            report.Check(command, "stale-head", stableHead == newHead, stableHead.ToString());
            string reopenedRelease = StoreRelease.Release(reopened);
            report.Check(command, "reopened-release", reopenedRelease.Length == 0, reopenedRelease);

            var verify = store.Fork("main", sandbox.PathOf("ws-verify"));
            string verifyErrors = Verify.RootTree(verify.Root, files, index => index == 0 ? 1 : 0);
            report.Check(command, "head-content", verifyErrors.Length == 0, verifyErrors);
            report.Check(command, "head-added", File.Exists(Path.Combine(verify.Root, "added.txt")));
            string verifyCleanup = Workspaces.Close(verify, true);
            report.Check(command, "verify-cleanup", verifyCleanup.Length == 0, verifyCleanup);

            var restore = store.Fork("main", sandbox.PathOf("ws-restore"));
            var protecting = restore.Restore(initial);
            report.Check(command, "restore-protect", protecting.Id.ToString().Length > 0, protecting.Id.ToString());
            string restoreErrors = Verify.RootTree(restore.Root, files, _ => 0);
            report.Check(command, "restore-content", restoreErrors.Length == 0, restoreErrors);
            report.Check(command, "restore-removes-added", !File.Exists(Path.Combine(restore.Root, "added.txt")));
            string restoreCleanup = Workspaces.Close(restore, true);
            report.Check(command, "restore-cleanup", restoreCleanup.Length == 0, restoreCleanup);

            store.CreateBranch("feature", initial);
            report.Check(command, "create-branch", store.Head("feature") == initial, store.Head("feature").ToString());
            store.CollectGarbage();
            report.Check(command, "gc-head", store.Head("main") == newHead, store.Head("main").ToString());
            report.Check(command, "gc-manifest", store.Manifest(newHead) != null);
            string gcContent = Verify.Generation(store, newHead, files, index => index == 0 ? 1 : 0);
            report.Check(command, "gc-content", gcContent.Length == 0, gcContent);

            try
            {
                string attachRoot = sandbox.CreatedDirectory("attach-root");
                File.WriteAllText(Path.Combine(attachRoot, "attached.txt"), "attached\n");
                var attached = store.Attach("main", attachRoot);
                var attachedCheckpoint = attached.Checkpoint();
                report.Info(command, "attach", "checkpoint=" + attachedCheckpoint.Id +
                    "; changed=" + attachedCheckpoint.ChangedPaths.ToString(CultureInfo.InvariantCulture));
                string attachedRelease = StoreRelease.Release(attached);
                report.Check(command, "attach-release", attachedRelease.Length == 0, attachedRelease);
            }
            catch (Exception exception)
            {
                report.Info(command, "attach", exception.GetType().Name + ": " + exception.Message);
            }

            released = true;
            string close = StoreRelease.Release(store);
            report.Check(command, "store-close", close.Length == 0, close);

            var reopenedStore = SnapshotStore.Open(sandbox.PathOf("store"));
            try
            {
                report.Check(command, "store-reopen-head", reopenedStore.Head("main") == newHead, reopenedStore.Head("main").ToString());
                var reopenVerify = reopenedStore.Fork("main", sandbox.PathOf("ws-reopen"));
                string reopenErrors = Verify.RootTree(reopenVerify.Root, files, index => index == 0 ? 1 : 0);
                report.Check(command, "store-reopen-content", reopenErrors.Length == 0, reopenErrors);
                string reopenCleanup = Workspaces.Close(reopenVerify, true);
                report.Check(command, "store-reopen-cleanup", reopenCleanup.Length == 0, reopenCleanup);
            }
            finally
            {
                StoreRelease.Release(reopenedStore);
            }
        }
        finally
        {
            if (!released) StoreRelease.Release(store);
        }
        sandbox.Complete = true;
    }
}
