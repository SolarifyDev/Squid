namespace Squid.Message.Attributes;

/// <summary>
/// Marks a command as opting out of HTTP <c>Idempotency-Key</c> replay caching and OpenAPI header documentation.
/// Used for anonymous pre-session commands and interactive commands whose responses carry one-time secrets
/// (such as MFA enrollment setup material, JWTs, or recovery codes) that idempotency storage would strip.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NoIdempotencyAttribute : Attribute
{
}
