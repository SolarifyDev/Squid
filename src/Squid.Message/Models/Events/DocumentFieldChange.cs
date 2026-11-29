namespace Squid.Message.Models.Events;

/// <summary>
/// One changed field of an edited document, as recorded on its DocumentModified event. A secret field records only that
/// it changed: <see cref="OldValue"/> and <see cref="NewValue"/> stay null so the secret never reaches the audit history.
/// </summary>
public sealed record DocumentFieldChange
{
    public required string Field { get; init; }

    public string OldValue { get; init; }

    public string NewValue { get; init; }

    public bool IsSecret { get; init; }
}
