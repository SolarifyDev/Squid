using Squid.Message.Enums;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// A canonical operation as an AI agent finds it: its OpenAPI operation id, summary, method and path, whether it reads or changes
/// (<see cref="Kind"/>: <c>read</c> or <c>change</c>), a command's risk tier, the same agent facts the OpenAPI document publishes as
/// <c>x-squid-agent</c>, and <see cref="How"/> an agent sends it: <c>call_read</c> (a read), <c>preview_plan</c> (a change made through a plan),
/// <c>apply_plan</c> (the apply of a plan) or <c>direct</c> (only on its own route, outside any plan).
/// </summary>
public class AgentOperationDto
{
    public string OperationId { get; set; }

    public string Summary { get; set; }

    public string HttpMethod { get; set; }

    public string Path { get; set; }

    public string Kind { get; set; }

    public ChangeRisk? Risk { get; set; }

    public AgentOperationFactsDto Agent { get; set; }

    public string How { get; set; }
}

/// <summary>
/// The <c>x-squid-agent</c> facts of an operation, each answered by the AI-agent gate's own decision table for its message:
/// <see cref="PlanRequired"/> is <c>always</c>, <c>bySpacePolicy</c>, <c>whenTouchingProtectedEnvironment</c>, <c>never</c> or <c>notAvailable</c>.
/// </summary>
public class AgentOperationFactsDto
{
    public bool HumanOnly { get; set; }

    public bool Plannable { get; set; }

    public string PlanRequired { get; set; }

    public bool IdempotencyKeyRequired { get; set; }

    public bool AllowedWhenReadOnly { get; set; }
}
