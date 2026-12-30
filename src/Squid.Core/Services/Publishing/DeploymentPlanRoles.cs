using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

internal static class DeploymentPlanRoles
{
    /// <summary>The same plan with these roles in every step.</summary>
    public static DeploymentPlan WithRoles(this DeploymentPlan plan, List<string> roles) => new() { Inputs = plan.Inputs, Steps = plan.Steps.Select(s => new PlanStep { Name = s.Name, TargetRoles = roles, Actions = s.Actions }).ToList() };
}
