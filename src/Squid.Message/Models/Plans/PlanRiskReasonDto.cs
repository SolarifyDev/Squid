namespace Squid.Message.Models.Plans;

/// <summary>
/// Why an operation is riskier than its message declares, under a stable <see cref="Code"/>: <see cref="ProtectedEnvironment"/> when it
/// touches an environment marked protected (<see cref="EnvironmentId"/>, <see cref="EnvironmentName"/>). The operation keeps its declared risk; for an AI
/// agent each reason raises the plan to High (so a person confirms it), and a direct call of the operation needs a plan.
/// </summary>
public class PlanRiskReasonDto
{
    public const string ProtectedEnvironment = "ProtectedEnvironment";

    public string Code { get; set; }

    public int? EnvironmentId { get; set; }

    public string EnvironmentName { get; set; }
}
