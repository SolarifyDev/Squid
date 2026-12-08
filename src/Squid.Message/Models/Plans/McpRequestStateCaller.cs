namespace Squid.Message.Models.Plans;

/// <summary>Who an MCP request state is asked of, or brought back by: the signed-in user and the API key the request authenticated with (null for a session).</summary>
public sealed record McpRequestStateCaller(int UserId, int? ApiKeyId);
