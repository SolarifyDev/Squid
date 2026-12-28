using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.OwnSteps;

/// <summary>Tells whether the steps publishing owns are still as it made them, from the fingerprint it left in the project's marker.</summary>
internal static class OwnStepsComparison
{
    /// <summary>
    /// False as well when it cannot be told. Roles alone make no difference, because new steps get the roles the old ones have; only when the steps have different ones would a rebuild lose them.
    /// </summary>
    public static bool AreAsMade(PublishedProjectMarker marker, IReadOnlyList<DeploymentStepSnapshotDataDto> steps, int feedId, IReadOnlyCollection<string> askedRoles)
    {
        if (steps.Count == 0 || !HaveSameRoles(steps) || !steps.All(s => HasNothingAdded(s, feedId))) return false;

        var plan = OwnStepsReader.PlanOf(steps);

        if (marker.StepsHash != null) return DeploymentPlanFingerprint.WithoutRoles(plan) == marker.StepsHash;

        return RolesItMayHaveHad(OwnStepsReader.RolesOf(steps[0]), askedRoles).Any(roles => DeploymentPlanFingerprint.Of(plan.WithRoles(roles)) == marker.PlanHash);
    }

    /// <summary>All there is to these steps, so that an answer about them counts for nothing else.</summary>
    public static string Sha256(IEnumerable<DeploymentStepSnapshotDataDto> steps) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(steps.Select(Canonical))))).ToLowerInvariant();

    // Until 1.9.17 the only fingerprint had the roles of that time in it. An app published from Apps got one role.
    private static IEnumerable<List<string>> RolesItMayHaveHad(List<string> stored, IReadOnlyCollection<string> asked) => [stored, asked.ToList(), .. stored.Select(role => new List<string> { role })];

    private static bool HaveSameRoles(IReadOnlyList<DeploymentStepSnapshotDataDto> steps)
    {
        var first = OwnStepsReader.RolesOf(steps[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return steps.Skip(1).All(s => first.SetEquals(OwnStepsReader.RolesOf(s)));
    }

    // What the fingerprint leaves out is the same in every step publishing makes.
    private static bool HasNothingAdded(DeploymentStepSnapshotDataDto step, int feedId) =>
        step is { StepType: MadeStep.Type, Condition: MadeStep.Condition, StartTrigger: MadeStep.StartTrigger, PackageRequirement: MadeStep.PackageRequirement, IsDisabled: false, IsRequired: true }
        && step.Properties.Keys.All(k => k is SpecialVariables.Step.TargetRoles or PublishedProjectMarker.OwnedStepProperty)
        && step.ActionSnapshots.All(a => HasNothingAdded(a, feedId));

    private static bool HasNothingAdded(DeploymentActionSnapshotDataDto action, int feedId) =>
        action is { IsDisabled: false, IsRequired: true, WorkerPoolId: null, CanBeUsedForProjectVersioning: false, Environments.Count: 0, ExcludedEnvironments.Count: 0, Channels.Count: 0, MachineRoles.Count: 0 }
        && (!action.Properties.TryGetValue(SpecialVariables.Action.PackageFeedId, out var feed) || feed == feedId.ToString(CultureInfo.InvariantCulture));

    private static object Canonical(DeploymentStepSnapshotDataDto step) => new
    {
        step.Name, step.StepType, step.Condition, step.StartTrigger, step.PackageRequirement, step.IsDisabled, step.IsRequired,
        Properties = Sorted(step.Properties),
        Actions = step.ActionSnapshots.OrderBy(a => a.ActionOrder).Select(Canonical)
    };

    private static object Canonical(DeploymentActionSnapshotDataDto action) => new
    {
        action.Name, action.ActionType, action.IsDisabled, action.IsRequired, action.WorkerPoolId, action.CanBeUsedForProjectVersioning,
        Properties = Sorted(action.Properties),
        Environments = action.Environments.Order(),
        ExcludedEnvironments = action.ExcludedEnvironments.Order(),
        Channels = action.Channels.Order(),
        MachineRoles = action.MachineRoles.Order(StringComparer.Ordinal)
    };

    private static IEnumerable<string[]> Sorted(Dictionary<string, string> properties) => properties.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, p.Value });
}
