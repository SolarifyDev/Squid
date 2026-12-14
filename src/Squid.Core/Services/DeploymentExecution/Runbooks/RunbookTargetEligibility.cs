using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Runbooks;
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

    public static bool AppliesToEnvironment(DeploymentActionSnapshotDataDto action, int environmentId)
    {
        if (action.ExcludedEnvironments.Contains(environmentId))
            return false;

        return action.Environments.Count == 0 || action.Environments.Contains(environmentId);
    }

    public static bool IsServerOrStepLevel(
        DeploymentStepSnapshotDataDto step,
        DeploymentActionSnapshotDataDto action,
        IActionHandlerRegistry actionHandlerRegistry = null)
    {
        if (string.Equals(step.Properties.GetValueOrDefault(SpecialVariables.Step.RunOnServer), "true", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(action.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptExecutionLocation), "Server", StringComparison.OrdinalIgnoreCase))
            return true;

        if (actionHandlerRegistry != null)
            return actionHandlerRegistry.ResolveScope(RunbookPublicationValidator.ToActionDto(step.Id, action)) == ExecutionScope.StepLevel;

        return false;
    }

    public static bool IsEnvironmentEligible(
        DeploymentProcessSnapshotDataDto process,
        int spaceId,
        int environmentId,
        IEnumerable<Machine> machines,
        ITransportRegistry transportRegistry = null,
        IActionHandlerRegistry actionHandlerRegistry = null)
    {
        var applicableActions = GetEnabledActions(process)
            .Where(pair => AppliesToEnvironment(pair.Action, environmentId))
            .ToList();

        if (applicableActions.Count == 0)
            return false;

        var machineList = machines as IReadOnlyCollection<Machine> ?? machines.ToList();

        return applicableActions.All(pair =>
            IsServerOrStepLevel(pair.Step, pair.Action, actionHandlerRegistry)
            || FindTargets(machineList, spaceId, environmentId, pair.Step, pair.Action, transportRegistry).Any());
    }

    public static IEnumerable<Machine> FindTargets(
        IEnumerable<Machine> machines,
        int spaceId,
        int environmentId,
        DeploymentStepSnapshotDataDto step,
        DeploymentActionSnapshotDataDto action,
        ITransportRegistry transportRegistry = null)
    {
        if (!AppliesToEnvironment(action, environmentId))
            return [];

        var stepRoles = StepRoleMatcher.RequiredRolesSet(step.Properties);
        var actionRoles = action.MachineRoles.ToHashSet(StringComparer.OrdinalIgnoreCase);

        return machines.Where(machine =>
            machine.SpaceId == spaceId
            && !machine.IsDisabled
            && IsHealthyForRun(machine)
            && DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Contains(environmentId)
            && MatchesRoles(machine, stepRoles, actionRoles)
            && HasSupportedTransport(machine.Endpoint, action, transportRegistry));
    }

    public static List<Machine> FindExcludedByHealth(
        IEnumerable<Machine> machines,
        int spaceId,
        int environmentId,
        DeploymentProcessSnapshotDataDto process,
        ITransportRegistry transportRegistry = null,
        IActionHandlerRegistry actionHandlerRegistry = null)
    {
        var machineList = machines as IReadOnlyCollection<Machine> ?? machines.ToList();
        var excludedIds = new HashSet<int>();

        foreach (var (step, action) in GetEnabledActions(process))
        {
            if (!AppliesToEnvironment(action, environmentId) || IsServerOrStepLevel(step, action, actionHandlerRegistry))
                continue;

            var stepRoles = StepRoleMatcher.RequiredRolesSet(step.Properties);
            var actionRoles = action.MachineRoles.ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var machine in machineList)
            {
                if (machine.SpaceId == spaceId
                    && !machine.IsDisabled
                    && !IsHealthyForRun(machine)
                    && DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Contains(environmentId)
                    && MatchesRoles(machine, stepRoles, actionRoles)
                    && HasSupportedTransport(machine.Endpoint, action, transportRegistry))
                {
                    excludedIds.Add(machine.Id);
                }
            }
        }

        return machineList
            .Where(m => excludedIds.Contains(m.Id))
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Id)
            .ToList();
    }

    private static bool IsHealthyForRun(Machine machine)
        => machine.HealthStatus != MachineHealthStatus.Unavailable
           && machine.HealthStatus != MachineHealthStatus.Unhealthy;

    private static bool MatchesRoles(Machine machine, HashSet<string> stepRoles, HashSet<string> actionRoles)
    {
        var machineRoles = DeploymentTargetFinder.ParseRoles(machine.Roles);
        return (stepRoles.Count == 0 || machineRoles.Overlaps(stepRoles))
            && (actionRoles.Count == 0 || machineRoles.Overlaps(actionRoles));
    }

    private static bool HasSupportedTransport(string endpoint, DeploymentActionSnapshotDataDto action, ITransportRegistry transportRegistry)
    {
        var style = CommunicationStyleParser.Parse(endpoint);
        if (style == CommunicationStyle.Unknown)
            return false;

        if (transportRegistry != null)
        {
            var transport = transportRegistry.Resolve(style);
            if (transport == null)
                return false;

            var supportedActions = transport.Capabilities?.SupportedActionTypes;
            if (supportedActions is { Count: > 0 }
                && !string.IsNullOrWhiteSpace(action?.ActionType)
                && !supportedActions.Contains(action.ActionType))
            {
                return false;
            }
        }

        return HasValidEndpointConfiguration(style, endpoint);
    }

    private static bool HasValidEndpointConfiguration(CommunicationStyle style, string endpoint) => style switch
    {
        CommunicationStyle.TentacleListening => EndpointJsonHelper.ParseTentacleListeningEndpoint(endpoint) != null,
        CommunicationStyle.TentaclePolling or CommunicationStyle.KubernetesAgent => EndpointJsonHelper.ParseHalibutEndpoint(endpoint) != null,
        CommunicationStyle.Ssh => !string.IsNullOrWhiteSpace(EndpointJsonHelper.GetField(endpoint, "Host")),
        CommunicationStyle.KubernetesApi => !string.IsNullOrWhiteSpace(EndpointJsonHelper.GetField(endpoint, "ClusterUrl")),
        CommunicationStyle.OpenClaw => !string.IsNullOrWhiteSpace(EndpointJsonHelper.GetField(endpoint, "BaseUrl")),
        _ => true
    };
}
