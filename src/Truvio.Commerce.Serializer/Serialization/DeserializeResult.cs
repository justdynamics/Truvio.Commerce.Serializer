namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>One content document, identified by its stable GUID. No field values are returned.</summary>
public sealed record ContentRecord(string Kind, Guid Id, string Action, string? Reason = null);

public record DeserializeResult
{
    public IReadOnlyList<ContentRecord> Records { get; init; } = Array.Empty<ContentRecord>();
    public int Created { get; init; }
    public int Updated { get; init; }
    public int Skipped { get; init; }
    public int Failed { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    /// <summary>Content ownership R7: what the run did (dry run: would do) to item lists.</summary>
    public ItemListCounts ItemLists { get; init; } = ItemListCounts.Zero;

    public bool HasErrors => Failed > 0 || Errors.Count > 0;

    public string Summary =>
        $"Deserialization complete: {Created} created, {Updated} updated, " +
        $"{Skipped} skipped, {Failed} failed.";
}
