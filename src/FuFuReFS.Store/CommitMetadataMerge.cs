namespace FuFuReFS.Store;

public sealed partial class MergeRules
{
    private CommitMetadata? auditMetadata;

    /// <summary>Optional audit metadata recorded in the manifest of the merge generation a three-way merge
    /// creates, through <see cref="SnapshotStore.MergeBranches"/> or <see cref="SnapshotStore.Publish"/>.
    /// Validated strictly when set; null (the default) records none. Rules stay declarative: the value is
    /// only stored, never interpreted, and it does not influence any strategy. A fast-forward merge
    /// publishes the source generation unchanged, so there is no new manifest that could carry it.</summary>
    public CommitMetadata? AuditMetadata
    {
        get => auditMetadata;
        set => auditMetadata = value?.Validated();
    }
}
