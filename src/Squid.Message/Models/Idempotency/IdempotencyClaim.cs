namespace Squid.Message.Models.Idempotency;

/// <summary>
/// One submitted command's claim on an <c>Idempotency-Key</c>: the key is scoped by the caller (user and API key, 0 for a session), the space
/// and the message type, and <see cref="RequestHash"/> tells a retry of the same request from a different request reusing the key.
/// </summary>
public sealed record IdempotencyClaim(int UserId, int ApiKeyId, int SpaceId, string MessageType, string Key, string RequestHash);
