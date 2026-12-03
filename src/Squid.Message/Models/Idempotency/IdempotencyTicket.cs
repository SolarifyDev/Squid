namespace Squid.Message.Models.Idempotency;

/// <summary>The record a submitted command holds while it runs: completed with its response, or released when it fails.</summary>
public sealed record IdempotencyTicket(long RecordId);
