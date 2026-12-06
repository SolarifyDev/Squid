namespace Squid.Api.Mcp.Exceptions;

/// <summary>
/// The person asked to confirm a plan through the MCP client did not confirm it (<see cref="Reason"/>: <c>decline</c>, <c>cancel</c> or
/// <c>unconfirmed</c>). Nothing was sent, so nothing ran and the token is unused. Not a failure: the tool answers that the plan was not applied.
/// </summary>
public sealed class PlanNotConfirmedException(string planId, string reason) : InvalidOperationException($"Plan {planId} was not confirmed ({reason}); nothing ran")
{
    public string PlanId { get; } = planId;

    public string Reason { get; } = reason;
}
