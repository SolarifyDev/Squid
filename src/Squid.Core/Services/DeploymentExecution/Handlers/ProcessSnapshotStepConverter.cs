using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

public static class ProcessSnapshotStepConverter
{
    public static List<DeploymentStepDto> Convert(DeploymentProcessSnapshotDto processSnapshot) =>
        processSnapshot.Data.StepSnapshots.OrderBy(step => step.StepOrder)
            .Select(step => ConvertStep(processSnapshot.Id, step, step.StepOrder, step.ActionSnapshots)).ToList();

    internal static DeploymentStepDto ConvertStep(int snapshotId, DeploymentStepSnapshotDataDto stepSnap, int stepOrder,
        IEnumerable<DeploymentActionSnapshotDataDto> actions) =>
            new()
            {
                Id = stepSnap.Id,
                ProcessId = snapshotId,
                StepOrder = stepOrder,
                Name = stepSnap.Name,
                StepType = stepSnap.StepType,
                Condition = stepSnap.Condition,
                StartTrigger = stepSnap.StartTrigger ?? string.Empty,
                PackageRequirement = stepSnap.PackageRequirement ?? string.Empty,
                IsDisabled = stepSnap.IsDisabled,
                IsRequired = stepSnap.IsRequired,
                CreatedDate = stepSnap.CreatedDate,
                Properties = stepSnap.Properties.Select(
                    kvp => new DeploymentStepPropertyDto
                    {
                        StepId = stepSnap.Id,
                        PropertyName = kvp.Key,
                        PropertyValue = kvp.Value
                    }).ToList(),
                Actions = actions.Select(
                    action => new DeploymentActionDto
                    {
                        Id = action.Id,
                        StepId = stepSnap.Id,
                        ActionOrder = action.ActionOrder,
                        Name = action.Name,
                        ActionType = action.ActionType,
                        WorkerPoolId = action.WorkerPoolId,
                        IsDisabled = action.IsDisabled,
                        IsRequired = action.IsRequired,
                        CanBeUsedForProjectVersioning = action.CanBeUsedForProjectVersioning,
                        CreatedDate = action.CreatedDate,
                        Properties = action.Properties.Select(
                            kvp => new DeploymentActionPropertyDto
                            {
                                ActionId = action.Id,
                                PropertyName = kvp.Key,
                                PropertyValue = kvp.Value
                            }).ToList(),
                        Environments = action.Environments ?? new List<int>(),
                        ExcludedEnvironments = action.ExcludedEnvironments ?? new List<int>(),
                        Channels = action.Channels ?? new List<int>(),
                        MachineRoles = action.MachineRoles ?? new List<string>()
                    }).ToList()
            };
}
