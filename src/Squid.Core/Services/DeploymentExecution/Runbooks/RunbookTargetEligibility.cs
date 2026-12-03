using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.DeploymentExecution.Runbooks;

internal static class RunbookTargetEligibility
{
    public static IEnumerable<(DeploymentStepSnapshotDataDto Step, DeploymentActionSnapshotDataDto Action)> GetEnabledActions(
        DeploymentProcessSnapshotDataDto process) => process.StepSnapshots
        .Where(step => !step.IsDisabled)
        .OrderBy(step => step.StepOrder)
        .SelectMany(step => step.ActionSnapshots.Where(action => !action.IsDisabled)
            .OrderBy(action => action.ActionOrder).Select(action => (step, action)));

    public static IEnumerable<Machine> FindTargets(
        IEnumerable<Machine> machines,
        int spaceId,
        int environmentId,
        DeploymentStepSnapshotDataDto step,
        DeploymentActionSnapshotDataDto action)
    {
        if (action.ExcludedEnvironments.Contains(environmentId)
            || (action.Environments.Count > 0 && !action.Environments.Contains(environmentId)))
            return [];

        var stepRoles = DeploymentTargetFinder.ParseCsvRoles(
            step.Properties.GetValueOrDefault(SpecialVariables.Step.TargetRoles)
            ?? step.Properties.GetValueOrDefault("TargetRoles"));
        var actionRoles = action.MachineRoles.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return machines.Where(machine =>
            machine.SpaceId == spaceId
            && !machine.IsDisabled
            && machine.HealthStatus != MachineHealthStatus.Unavailable
            && DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Contains(environmentId)
            && MatchesRoles(machine, stepRoles, actionRoles)
            && HasSupportedEndpoint(machine.Endpoint));
    }

    private static bool MatchesRoles(Machine machine, HashSet<string> stepRoles, HashSet<string> actionRoles)
    {
        var machineRoles = DeploymentTargetFinder.ParseRoles(machine.Roles);
        return (stepRoles.Count == 0 || machineRoles.Overlaps(stepRoles))
            && (actionRoles.Count == 0 || machineRoles.Overlaps(actionRoles));
    }

    private static bool HasSupportedEndpoint(string endpoint) => CommunicationStyleParser.Parse(endpoint) switch
    {
        CommunicationStyle.TentacleListening => EndpointJsonHelper.ParseTentacleListeningEndpoint(endpoint) != null,
        CommunicationStyle.TentaclePolling => EndpointJsonHelper.ParseHalibutEndpoint(endpoint) != null,
        _ => false
    };
}
