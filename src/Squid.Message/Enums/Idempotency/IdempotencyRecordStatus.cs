namespace Squid.Message.Enums.Idempotency;

/// <summary>The state of an <c>idempotency_record</c> row. Persisted as <c>smallint</c>: never renumber.</summary>
public enum IdempotencyRecordStatus : short
{
    InProgress = 1,
    Completed = 2
}
