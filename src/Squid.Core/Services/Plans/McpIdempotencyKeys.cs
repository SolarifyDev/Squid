namespace Squid.Core.Services.Plans;

/// <summary>
/// The <c>Idempotency-Key</c> the MCP endpoint applies a plan with when the call names none: <c>mcp-</c> and the first 32 hex characters of the
/// SHA-256 of the plan token. The same token is the same key, so a model that retries an apply with the same arguments gets the first result again
/// (a failed one included) and never runs it twice. Resuming a plan that failed or was interrupted takes a new <c>idempotencyKey</c>.
/// </summary>
public static class McpIdempotencyKeys
{
    public const string Prefix = "mcp-";

    public static string DefaultFor(string token) => Prefix + McpRequestStateCodec.TokenHash(token)[..32];
}
