using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Idempotency.Exceptions;

/// <summary>An earlier request with the same key is still running: retry after a moment to receive its answer. Mapped to 409 with <c>Retry-After</c>.</summary>
public sealed class IdempotentRequestInFlightException(string messageType) : InvalidOperationException($"A {messageType} request with the same {IdempotencyHeaders.Key} is still in progress; retry shortly"), IResourceConflictException
{
    public const string ErrorKind = "IdempotentRequestInFlight";

    public const int RetryAfterSeconds = 1;

    public string MessageType { get; } = messageType;
}
