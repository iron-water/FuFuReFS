using System.Text;
using System.Text.Json.Serialization;

namespace FuFuReFS.Store;

/// <summary>Who asked for a generation and why, as recorded in the generation manifest. Every field is
/// optional, but at least one has to be present so an empty record is never stored. Values are kept
/// verbatim and validated strictly: no control characters (a message may contain tab and line breaks),
/// no leading or trailing whitespace outside the message, valid UTF-16 text and a bounded UTF-8 length.
/// The member is optional on disk: manifests written before it existed read back with no metadata and
/// older v2 readers ignore the property they do not know.</summary>
public sealed record CommitMetadata
{
    /// <summary>Maximum UTF-8 bytes of <see cref="Caller"/>. Shared by every identifier field.</summary>
    public const int MaxIdentifierBytes = 128;
    public const int MaxCallerBytes = MaxIdentifierBytes;
    public const int MaxOriginBytes = MaxIdentifierBytes;
    public const int MaxCorrelationIdBytes = MaxIdentifierBytes;
    /// <summary>Maximum UTF-8 bytes of <see cref="Message"/>, which may span several lines.</summary>
    public const int MaxMessageBytes = 1024;

    /// <summary>Identity of the person, agent or program that asked for the commit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Caller { get; init; }

    /// <summary>Free text describing the commit. Tabs and line breaks are allowed, other control characters are not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Where the change came from, such as a workspace path, a host operation or a merged branch.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }

    /// <summary>Caller supplied identifier that ties several commits to one external operation or trace.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; init; }

    /// <summary>Validates every present field against the strict limits and returns this instance, so a
    /// value can be attached with <c>value?.Validated()</c>. Nothing is trimmed, normalized or truncated:
    /// a value that breaks a rule is rejected with an <see cref="ArgumentException"/>.</summary>
    public CommitMetadata Validated()
    {
        Check(Caller, nameof(Caller), MaxCallerBytes, multiline: false);
        Check(Message, nameof(Message), MaxMessageBytes, multiline: true);
        Check(Origin, nameof(Origin), MaxOriginBytes, multiline: false);
        Check(CorrelationId, nameof(CorrelationId), MaxCorrelationIdBytes, multiline: false);
        if (Caller is null && Message is null && Origin is null && CorrelationId is null)
            throw new ArgumentException("Commit metadata requires at least one of Caller, Message, Origin or CorrelationId.");
        return this;
    }

    /// <summary>Validates metadata read back from a manifest. A violation there is damaged or foreign
    /// data rather than a caller mistake, so it is reported as <see cref="InvalidDataException"/>.</summary>
    internal static CommitMetadata? Stored(CommitMetadata? value)
    {
        if (value is null) return null;
        try { return value.Validated(); }
        catch (ArgumentException e) { throw new InvalidDataException("Invalid commit metadata in generation manifest.", e); }
    }

    private static void Check(string? value, string name, int maxBytes, bool multiline)
    {
        if (value is null) return;
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Commit metadata field must not be blank.", name);
        foreach (char c in value)
        {
            // Only the message may carry layout characters; every other control character is refused.
            if (char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t'))
                throw new ArgumentException("Commit metadata field contains a control character.", name);
        }
        if (!multiline && value != value.Trim())
            throw new ArgumentException("Commit metadata field must not start or end with whitespace.", name);
        int bytes;
        try { bytes = SnapshotStore.StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException) { throw new ArgumentException("Commit metadata field is not valid text.", name); }
        if (bytes > maxBytes)
            throw new ArgumentException($"Commit metadata field exceeds {maxBytes} UTF-8 bytes.", name);
    }
}

/// <summary>Change statistics of one generation against its first logical parent, computed from the stored
/// manifests. Entries are compared by their manifest identity (the volume file id is ignored), exactly like
/// a logical diff. A move or a rename is one deletion and one addition; a metadata-only edit of an entry is
/// a modification. Directories and links count in Added, Modified and Deleted but never in the file counts
/// or byte totals. Statistics read manifests only: generations whose payloads were reclaimed still count,
/// and a missing manifest is reported through <see cref="Complete"/> instead of a guess.</summary>
public sealed record CommitStatistics
{
    /// <summary>Generation these statistics describe.</summary>
    public required GenerationId Generation { get; init; }
    /// <summary>First logical parent of <see cref="Generation"/>; null for a generation without logical
    /// parents, which is compared with an empty tree.</summary>
    public GenerationId? Basis { get; init; }
    /// <summary>False when the generation or its basis has no readable manifest chain. Every count is then
    /// zero because the difference could not be proven.</summary>
    public required bool Complete { get; init; }
    /// <summary>Entries present here that the basis lacks.</summary>
    public int Added { get; init; }
    /// <summary>Entries present in both whose stored identity differs.</summary>
    public int Modified { get; init; }
    /// <summary>Entries present in the basis that this generation lacks.</summary>
    public int Deleted { get; init; }
    /// <summary>Entries counted in <see cref="Added"/> whose kind here is a regular file.</summary>
    public int FilesAdded { get; init; }
    /// <summary>Entries counted in <see cref="Modified"/> that are a regular file on either side.</summary>
    public int FilesModified { get; init; }
    /// <summary>Entries counted in <see cref="Deleted"/> whose kind in the basis was a regular file.</summary>
    public int FilesDeleted { get; init; }
    /// <summary>Sum of the stored lengths of the regular files added here and of the new version of every
    /// modified regular file. A rewritten file therefore counts on both sides.</summary>
    public long BytesAdded { get; init; }
    /// <summary>Sum of the stored lengths of the regular files deleted here and of the old version of every
    /// modified regular file.</summary>
    public long BytesRemoved { get; init; }
    /// <summary>Total entries that differ between the basis and this generation.</summary>
    public int Changed => Added + Modified + Deleted;
    /// <summary>Difference of the byte totals, never negative for an addition-only generation.</summary>
    public long NetBytes => BytesAdded - BytesRemoved;
}
