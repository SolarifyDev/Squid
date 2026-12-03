namespace Squid.Core.Services.Idempotency.Exceptions;

/// <summary>The key was already used for a different request of the same kind: a retry must resend the request unchanged, a new request needs a new key. Mapped to 422.</summary>
public sealed class IdempotencyKeyReusedException(string messageType) : InvalidOperationException($"The {IdempotencyHeaders.Key} was already used for a different {messageType} request; send a new key for a new request")
{
    public const string ErrorKind = "IdempotencyKeyReused";

    public string MessageType { get; } = messageType;
}
