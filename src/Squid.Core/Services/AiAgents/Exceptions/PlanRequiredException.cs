using Squid.Message.Enums;

namespace Squid.Core.Services.AiAgents.Exceptions;

/// <summary>
/// An AI agent sent a change too risky to send directly (Medium where the space requires a plan, High, or one touching a protected environment).
/// Mapped to 428: preview it with <c>POST api/v2/plans</c> and apply the token with <c>POST api/v2/plans/apply</c>. Nothing ran and no
/// idempotency key was reserved.
/// </summary>
public sealed class PlanRequiredException(string messageType, ChangeRisk risk) : InvalidOperationException($"This change is {risk} risk for an AI agent: preview it with POST api/v2/plans, show the plan, then apply its token with POST api/v2/plans/apply")
{
    public const string ErrorKind = "PlanRequired";

    public string MessageType { get; } = messageType;

    public ChangeRisk Risk { get; } = risk;
}
