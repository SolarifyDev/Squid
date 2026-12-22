using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Plans;

/// <summary>
/// The preview of a whole plan. <see cref="Token"/> (with <see cref="ExpiresAt"/>) is issued only when no operation is blocked; it binds the
/// caller, the space, the exact request and the <see cref="StateFingerprint"/> of every existing resource the plan names. <see cref="Risk"/> is
/// the highest risk of its operations (for an AI agent, High when one touches a protected environment), and <see cref="RequiresConfirmation"/> whether a person must confirm it (in the AI agent's own harness) before an AI agent applies it.
/// </summary>
public class PlanDto
{
    /// <summary>Lets the caller apply the plan, so it is never stored: a stored copy of a response (an idempotent replay) leaves it out. An AI agent's answer carries it: the agent applies the plan with it.</summary>
    [SecretField, DeliveredToCaller]
    public string Token { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public ChangeRisk Risk { get; set; }

    public bool RequiresConfirmation { get; set; }

    public string StateFingerprint { get; set; }

    public List<PlanOperationPreviewDto> Operations { get; set; } = [];

    /// <summary>
    /// The secrets the plan waits for a person to enter (<c>{"$secret": "new"}</c>, or a slot not filled yet); while any is listed, the plan gets no
    /// token.
    /// </summary>
    public List<PlanSecretNeededDto> SecretsNeeded { get; set; } = [];

    /// <summary>
    /// Why the in-product assistant cannot apply this plan (an operation it may not apply, a protected environment), one issue each; only
    /// filled for a preview the assistant made. The assistant may still preview and explain any plan: it only cannot apply this one.
    /// </summary>
    public List<PlanIssueDto> AssistantRefusals { get; set; } = [];
}
