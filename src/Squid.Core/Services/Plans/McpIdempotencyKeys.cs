namespace Squid.Core.Services.Plans;

/// <summary>
/// The <c>Idempotency-Key</c> the MCP endpoint applies a plan (or sends a tool's direct change) with when the call names none: <c>mcp-</c> and the first 32 hex characters of the
/// SHA-256 of the plan token. The same token is the same key, so a model that retries an apply with the same arguments gets the first result again
/// (a failed one included) and never runs it twice. Resuming a plan that failed or was interrupted takes a new <c>idempotencyKey</c>.
/// </summary>
public static class McpIdempotencyKeys
{
    public const string Prefix = "mcp-";

    public static string DefaultFor(string token) => Prefix + McpRequestStateCodec.TokenHash(token)[..32];

    /// <summary>
    /// The key of a tool call that sends a direct change and names none: the same tool with the same arguments (canonical JSON) is the same key,
    /// so a retry replays the first answer. A tool whose answer lives only <paramref name="answerLifetime"/> (an upload URL) also keys by the
    /// slot of that length <paramref name="now"/> falls in: a replay within the slot answers what was issued in it (still alive, since it lives a
    /// whole slot), and the next slot is a new key, so a replay never hands back a dead answer.
    /// </summary>
    public static string ForCall(string toolName, string canonicalArguments, DateTimeOffset now, TimeSpan? answerLifetime) => DefaultFor($"{toolName}\n{canonicalArguments}\n{SlotOf(now, answerLifetime)}");

    private static long SlotOf(DateTimeOffset now, TimeSpan? answerLifetime) => answerLifetime is { Ticks: > 0 } lifetime ? now.UtcTicks / lifetime.Ticks : 0;
}
