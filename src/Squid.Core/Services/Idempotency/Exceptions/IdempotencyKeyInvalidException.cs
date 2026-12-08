namespace Squid.Core.Services.Idempotency.Exceptions;

/// <summary>The <c>Idempotency-Key</c> header is empty, longer than 128 characters, or holds a character outside <c>[A-Za-z0-9_.:-]</c>. Mapped to 400.</summary>
public sealed class IdempotencyKeyInvalidException() : InvalidOperationException($"The {IdempotencyHeaders.Key} header must be 1-{IdempotencyHeaders.MaxKeyLength} characters of letters, digits, '_', '.', ':' or '-'")
{
    public const string ErrorKind = "IdempotencyKeyInvalid";
}
