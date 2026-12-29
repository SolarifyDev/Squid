using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.OwnSteps;

/// <summary>Reads the steps publishing owns, as a process or a release holds them now, back into what they were made from.</summary>
internal static class OwnStepsReader
{
    public static List<DeploymentStepSnapshotDataDto> Of(DeploymentProcessSnapshotDataDto process) => process.StepSnapshots.Where(s => s.Properties.ContainsKey(PublishedProjectMarker.OwnedStepProperty)).OrderBy(s => s.StepOrder).ToList();

    /// <summary>The plan these steps would have been made from. What publishing adds to every plan is left out.</summary>
    public static DeploymentPlan PlanOf(IEnumerable<DeploymentStepSnapshotDataDto> steps) => new() { Steps = steps.Select(ToPlanStep).ToList() };

    public static List<string> RolesOf(DeploymentStepSnapshotDataDto step) => (step.Properties.GetValueOrDefault(SpecialVariables.Step.TargetRoles) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static PlanStep ToPlanStep(DeploymentStepSnapshotDataDto step) => new() { Name = step.Name, TargetRoles = RolesOf(step), Actions = step.ActionSnapshots.OrderBy(a => a.ActionOrder).Select(ToPlanAction).ToList() };

    private static PlanAction ToPlanAction(DeploymentActionSnapshotDataDto action)
    {
        var packageId = action.Properties.GetValueOrDefault(SpecialVariables.Action.PackageId);

        return new PlanAction
        {
            Name = action.Name,
            ActionType = action.ActionType,
            Package = packageId == null ? null : new PlanPackageReference { PackageId = packageId },
            Properties = action.Properties.Where(p => p.Key is not (SpecialVariables.Action.PackageId or SpecialVariables.Action.PackageFeedId)).ToDictionary(p => p.Key, p => p.Value)
        };
    }
}
