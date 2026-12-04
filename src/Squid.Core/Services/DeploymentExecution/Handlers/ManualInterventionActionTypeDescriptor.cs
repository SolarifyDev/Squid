using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>Spec of <see cref="ManualInterventionActionHandler"/>.</summary>
public sealed class ManualInterventionActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.Manual,
        Aliases = [SpecialVariables.ActionTypeAliases.ManualIntervention],
        DisplayName = "Manual Intervention Required",
        Summary = "Pause the deployment until a person proceeds or aborts it.",
        Category = ActionTypeCategory.Approval,
        Scope = ActionTypeScope.Step,
        TargetKinds = [],
        RunsOn = ActionRunsOn.Server,
        Package = ActionPackageModel.None,
        Properties =
        [
            TextKey(SpecialVariables.Action.ManualInstructions, "Tell the reviewer what to check before proceeding."),
            StringKey(SpecialVariables.Action.ManualResponsibleTeamIds, "List the ids of the teams responsible for responding, comma-separated.")
        ],
        Example = new Dictionary<string, string> { [SpecialVariables.Action.ManualInstructions] = "Confirm the release notes, then proceed." },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
