using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.Core.Services.Deployments.Runbooks;

internal static class RunbookPublicationValidator
{
    private const string ExecutionLocationProperty = "Squid.Action.Script.ExecutionLocation";

    public static void EnsureSupported(
        DeploymentProcessSnapshotDataDto draft,
        IActionHandlerRegistry actionHandlerRegistry = null)
    {
        if (draft?.StepSnapshots == null)
            throw Invalid("Runbook process snapshot is missing.");

        var steps = draft.StepSnapshots.Where(s => !s.IsDisabled).ToList();
        if (steps.Count == 0 || steps.All(s => s.ActionSnapshots.All(a => a.IsDisabled)))
            throw Invalid("Add at least one enabled step with an enabled action before publishing.");

        foreach (var step in steps)
        {
            foreach (var action in step.ActionSnapshots.Where(a => !a.IsDisabled))
            {
                if (string.IsNullOrWhiteSpace(action.ActionType))
                    throw Invalid($"Action '{action.Name}' must specify an action type.");

                if (actionHandlerRegistry != null && actionHandlerRegistry.Resolve(ToActionDto(step.Id, action)) == null)
                    throw Invalid($"Action '{action.Name}' uses unsupported action type '{action.ActionType}'.");

                if (action.Channels is { Count: > 0 } || action.CanBeUsedForProjectVersioning)
                    throw Invalid($"Action '{action.Name}' uses release-only settings that do not apply to Runbooks.");

                var executionLocation = action.Properties.GetValueOrDefault(ExecutionLocationProperty);
                if (string.Equals(executionLocation, "WorkerPool", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(executionLocation, "WorkerPoolForRoles", StringComparison.OrdinalIgnoreCase))
                {
                    throw Invalid($"Action '{action.Name}' uses unsupported execution location '{executionLocation}'.");
                }

                if (string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase))
                {
                    var scriptSource = action.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptSource);
                    if (string.Equals(scriptSource, "GitRepository", StringComparison.OrdinalIgnoreCase))
                        throw Invalid($"Action '{action.Name}' uses unsupported script source '{scriptSource}'.");

                    if ((string.IsNullOrEmpty(scriptSource) || string.Equals(scriptSource, "Inline", StringComparison.OrdinalIgnoreCase))
                        && string.IsNullOrWhiteSpace(action.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptBody)))
                    {
                        throw Invalid($"Action '{action.Name}' must have a non-empty inline script body.");
                    }
                }
            }
        }
    }

    internal static DeploymentActionDto ToActionDto(int stepId, DeploymentActionSnapshotDataDto action) => new()
    {
        Id = action.Id,
        StepId = stepId,
        ActionOrder = action.ActionOrder,
        Name = action.Name,
        ActionType = action.ActionType,
        WorkerPoolId = action.WorkerPoolId,
        IsDisabled = action.IsDisabled,
        IsRequired = action.IsRequired,
        CanBeUsedForProjectVersioning = action.CanBeUsedForProjectVersioning,
        Properties = action.Properties?.Select(kvp => new DeploymentActionPropertyDto
        {
            ActionId = action.Id,
            PropertyName = kvp.Key,
            PropertyValue = kvp.Value
        }).ToList() ?? []
    };

    private static RunbookValidationException Invalid(string message) =>
        new("runbook.unsupported_draft", "ProcessId", message);
}
