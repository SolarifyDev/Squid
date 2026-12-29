using System.Text.Json.Serialization;

namespace Squid.Message.Models.Events;

/// <summary>
/// Structured reference arguments for a document-audit event (created / modified / deleted),
/// serialized to the Event's jsonb <c>references</c> column. The history UI renders the
/// document type + name from these without a pre-baked English string.
/// </summary>
public sealed record DocumentEventReferences
{
    public required string DocumentType { get; init; }

    public string Name { get; init; }

    /// <summary>The id of the document; absent on events recorded before it was stored.</summary>
    public int? DocumentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProjectId { get; init; }

    /// <summary>The fields an edit changed, when the service that made the edit described them; omitted otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DocumentFieldChange> Changes { get; init; }
}
