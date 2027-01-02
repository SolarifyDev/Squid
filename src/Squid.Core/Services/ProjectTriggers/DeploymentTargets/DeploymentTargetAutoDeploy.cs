using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.DeploymentTargets;

public sealed record AutoDeployDeferral(string Reason, bool Wait = false);

public interface IDeploymentTargetAutoDeploy : IScopedDependency
{
    Task<AutoDeployDeferral> PrepareAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run, TriggerActionPlan plan, CancellationToken ct);
}

public sealed class DeploymentTargetAutoDeploy(
    IRepository repository,
    ITriggerDeploymentHistory history,
    IDeploymentSnapshotService snapshots) : IDeploymentTargetAutoDeploy
{
    public async Task<AutoDeployDeferral> PrepareAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run, TriggerActionPlan plan, CancellationToken ct)
    {
        var configuration = DeploymentTargetTriggerHandler.ReadConfiguration(definition.ConfigurationJson);
        var environmentId = plan.EnvironmentId.GetValueOrDefault();

        if (definition.TriggerType != ProjectTriggerTypes.DeploymentTarget || definition.ActionType != ProjectTriggerActions.AutoDeploy
            || plan.MachineAvailabilityEventId is not > 0 || plan.SpecificMachineIds is not [> 0]
            || !DeploymentTargetTriggerHandler.MatchesEnvironment(configuration, environmentId))
            throw new TriggerActionRejectedException("The saved auto-deploy target is invalid.");

        var machineId = plan.SpecificMachineIds[0];

        // Serialize catch-ups across all triggers in this project/environment until the task and its run commit.
        var lockKey = -(((long)definition.ProjectId << 32) | (uint)environmentId);
        await repository.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", ct).ConfigureAwait(false);

        var machine = await repository.QueryNoTracking<Machine>(m => m.Id == machineId && m.SpaceId == definition.SpaceId)
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (machine == null || !DeploymentTargetTriggerHandler.IsAvailable(machine)
            || !DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Contains(environmentId)
            || !DeploymentTargetTriggerHandler.MatchesTags(configuration, machine.Roles))
            return new("The machine is no longer an available target for this trigger.");

        var triggerRuns = repository.QueryNoTracking<ProjectTriggerRun>();
        var deploymentTasks = from deployment in repository.QueryNoTracking<Deployment>(
                d => d.SpaceId == definition.SpaceId && d.ProjectId == definition.ProjectId && d.EnvironmentId == environmentId)
            join task in repository.QueryNoTracking<ServerTask>(t => t.SpaceId == definition.SpaceId
                && t.ProjectId == definition.ProjectId && t.EnvironmentId == environmentId) on deployment.TaskId equals (int?)task.Id
            where !(task.State == TaskState.Pending && string.IsNullOrEmpty(task.JobId)
                && triggerRuns.Any(r => r.DeploymentId == deployment.Id && r.TaskId == task.Id
                    && r.Status == ProjectTriggerRunStatuses.Failed))
            select new
            {
                Deployment = deployment,
                Task = task,
                IsCatchup = triggerRuns.Any(r => r.DeploymentId == deployment.Id && r.ActionType == ProjectTriggerActions.AutoDeploy)
            };

        var now = DateTimeOffset.UtcNow;
        var importedTaskIds = OctopusImportSourceMapQueries.CreatedDestinationIds(
            repository.QueryNoTracking<OctopusImportSourceMap>(), OctopusResourceKind.ServerTask);
        var active = await deploymentTasks.Where(item =>
                (item.Task.State == TaskState.Pending || item.Task.State == TaskState.Executing
                 || item.Task.State == TaskState.Cancelling || item.Task.State == TaskState.Paused)
                && !(item.Task.State == TaskState.Pending && item.Task.QueueTime > now)
                && !importedTaskIds.Contains(item.Task.Id))
            .ToListAsync(ct).ConfigureAwait(false);
        var catchupExists = active.Any(item => item.IsCatchup
            && (item.Deployment.MachineId == machineId ||
                DeploymentTargetFinder.ParseTargetSelection(item.Deployment.Json).SpecificMachineIds.Contains(machineId)));

        if (catchupExists) return new("An auto-deployment for this machine is already in progress.");

        if (active.Any(item => !item.IsCatchup))
            return new("Waiting for the current environment deployment to finish.", Wait: true);

        var baseline = await history.FindLatestSuccessfulAsync(
            definition.SpaceId, definition.ProjectId, environmentId, ct: ct).ConfigureAwait(false);

        if (baseline == null) return new("There is no successful environment deployment to repeat.");

        var latest = await deploymentTasks.Where(item => !item.IsCatchup && item.Deployment.ReleaseId == baseline.ReleaseId
                && (item.Task.State == TaskState.Success || item.Task.State == TaskState.Failed
                    || item.Task.State == TaskState.Cancelled || item.Task.State == TaskState.TimedOut))
            .OrderByDescending(item => item.Task.CompletedTime ?? item.Deployment.CreatedDate).ThenByDescending(item => item.Deployment.Id)
            .Select(item => new { item.Deployment.MachineId, item.Deployment.Json, item.Task.State })
            .ToListAsync(ct).ConfigureAwait(false);
        var lastBaselineAttempt = latest.FirstOrDefault(item => item.MachineId == 0 && TriggerDeploymentHistory.CoversEnvironment(item.Json));

        if (lastBaselineAttempt != null && lastBaselineAttempt.State != TaskState.Success)
            return new("The current release's most recent full deployment failed or was cancelled.");

        var successfulQuery = deploymentTasks.Where(item => item.Task.State == TaskState.Success)
            .OrderByDescending(item => item.Task.CompletedTime ?? item.Deployment.CreatedDate).ThenByDescending(item => item.Deployment.Id)
            .Select(item => new
            {
                item.Deployment.Id,
                item.Deployment.ReleaseId,
                item.Deployment.DeployedToMachineIds,
                CompletedTime = item.Task.CompletedTime ?? item.Deployment.CreatedDate,
                item.IsCatchup
            });

        var request = DeploymentTargetFinder.ParseRequestPayload(baseline.RequestJson);
        var needBaselineCoverage = request.ReleaseId == baseline.ReleaseId && request.EnvironmentId == environmentId;
        (int DeploymentId, int ReleaseId, DateTimeOffset CompletedTime, bool IsCatchup)? lastOnMachine = null;
        List<int> baselineCoverage = null;
        var foundBaselineRow = !needBaselineCoverage;

        await foreach (var item in successfulQuery.AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
        {
            if (lastOnMachine == null && ReadMachineCoverage(item.DeployedToMachineIds)?.Contains(machineId) == true)
                lastOnMachine = (item.Id, item.ReleaseId, item.CompletedTime, item.IsCatchup);

            if (!foundBaselineRow && item.Id == baseline.DeploymentId)
            {
                baselineCoverage = ReadMachineCoverage(item.DeployedToMachineIds);
                foundBaselineRow = true;
            }

            if (lastOnMachine != null && foundBaselineRow) break;
        }

        if (lastOnMachine?.ReleaseId == baseline.ReleaseId
            && (!configuration.ShouldRedeploy || (lastOnMachine.Value.IsCatchup && lastOnMachine.Value.CompletedTime >= run.ObservedAt)))
            return new("The machine has already received the current release.");

        if (lastOnMachine != null && lastOnMachine.Value.ReleaseId != baseline.ReleaseId
            && (lastOnMachine.Value.CompletedTime > baseline.CompletedTime
                || (lastOnMachine.Value.CompletedTime == baseline.CompletedTime && lastOnMachine.Value.DeploymentId > baseline.DeploymentId)))
            return new("The machine has a more recent successful deployment than the environment baseline.");

        if (!configuration.ShouldRedeploy && baselineCoverage == null && machine.CreatedDate <= baseline.CompletedTime
            && (lastOnMachine == null || lastOnMachine.Value.CompletedTime < baseline.CompletedTime))
            return new("Machine coverage for the current deployment is unknown. Run a full deployment to establish coverage.");

        if (baseline.ProcessSnapshotId <= 0 || baseline.VariableSetSnapshotId <= 0)
            return new("The baseline deployment does not have replayable process and variable snapshots.");

        VariableSetSnapshotDto variableSnapshot;

        try
        {
            variableSnapshot = await snapshots.LoadVariableSetSnapshotAsync(baseline.VariableSetSnapshotId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentNullException or InvalidDataException or JsonException)
        {
            return new("The baseline deployment does not have a replayable variable snapshot.");
        }

        if (variableSnapshot?.Data?.Variables == null)
            return new("The baseline deployment does not have a replayable variable snapshot.");

        var variables = variableSnapshot.Data.Variables;

        // A stored prompt override belongs to the original operator. Do not replay it in an unattended task.
        if (variables.Any(variable => variable.IsPrompted && request.FormValues?.ContainsKey(variable.Name) == true)
            || PromptedVariableMerger.ValidateRequiredPrompts(variables, null).Count > 0)
            return new("The baseline deployment requires interactive variable values.");

        plan.ReleaseId = baseline.ReleaseId;
        plan.ChannelId = baseline.ChannelId;
        plan.BaselineDeploymentId = baseline.DeploymentId;
        plan.SkipActionIds = (request.SkipActionIds ?? []).Where(id => id > 0).Distinct().ToList();
        plan.UseGuidedFailure = request.UseGuidedFailure;

        return null;
    }

    private static List<int> ReadMachineCoverage(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            // Native pipeline writes numeric IDs. Imported machine IDs are strings owned by Octopus.
            return JsonSerializer.Deserialize<List<int>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
