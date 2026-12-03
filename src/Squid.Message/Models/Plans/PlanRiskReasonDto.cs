namespace Squid.Message.Models.Plans;

/// <summary>
/// Why an operation is riskier than its message declares, under a stable <see cref="Code"/>: <see cref="ProtectedEnvironment"/> when it
/// touches an environment marked protected (<see cref="EnvironmentId"/>, <see cref="EnvironmentName"/>). Reported only; the preview does not act on it.
/// </summary>
public class PlanRiskReasonDto
{
    public const string ProtectedEnvironment = "ProtectedEnvironment";

    public string Code { get; set; }

    public int? EnvironmentId { get; set; }

    public string EnvironmentName { get; set; }
}
