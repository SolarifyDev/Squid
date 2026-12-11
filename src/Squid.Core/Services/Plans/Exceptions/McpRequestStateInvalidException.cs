namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>
/// The request state an MCP client brought back with a person's answer is malformed, not signed by this server, expired, or was asked of another
/// caller or about another plan token. The answer is not trusted and nothing ran. The message never says which, so it cannot be used to probe.
/// </summary>
public sealed class McpRequestStateInvalidException() : InvalidOperationException("The confirmation could not be verified for this caller and plan, or it expired; nothing ran")
{
    public const string ErrorKind = "RequestStateInvalid";
}
