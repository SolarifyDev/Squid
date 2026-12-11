using Squid.Core.VariableSubstitution;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Variables;

public static class VariableExpander
{
    public static DeploymentActionDto ExpandActionProperties(DeploymentActionDto action, VariableDictionary variableDictionary, bool expandScriptBody = true)
    {
        if (action == null)
            return null;

        var clone = new DeploymentActionDto
        {
            Id = action.Id,
            StepId = action.StepId,
            ActionOrder = action.ActionOrder,
            Name = action.Name,
            ActionType = action.ActionType,
            WorkerPoolId = action.WorkerPoolId,
            IsDisabled = action.IsDisabled,
            IsRequired = action.IsRequired,
            CanBeUsedForProjectVersioning = action.CanBeUsedForProjectVersioning,
            CreatedDate = action.CreatedDate,
            Environments = action.Environments,
            ExcludedEnvironments = action.ExcludedEnvironments,
            Channels = action.Channels,
            MachineRoles = action.MachineRoles,
            Properties = action.Properties.Select(p => new DeploymentActionPropertyDto
            {
                Id = p.Id,
                ActionId = p.ActionId,
                PropertyName = p.PropertyName,
                PropertyValue = !expandScriptBody && string.Equals(p.PropertyName, SpecialVariables.Action.ScriptBody, StringComparison.OrdinalIgnoreCase)
                    ? p.PropertyValue
                    : ExpandString(p.PropertyValue, variableDictionary) ?? p.PropertyValue
            }).ToList()
        };

        return clone;
    }

    public static string ExpandString(string input, VariableDictionary variableDictionary)
    {
        if (input == null)
            return null;

        return variableDictionary.Evaluate(input);
    }
}
