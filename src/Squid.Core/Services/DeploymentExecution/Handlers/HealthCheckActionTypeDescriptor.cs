using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>Spec of <see cref="HealthCheckActionHandler"/>; values are the ones <c>HealthCheckActionHandler.ParseSettings</c> recognises.</summary>
public sealed class HealthCheckActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.HealthCheck,
        DisplayName = "Health Check",
        Summary = "Check the health of the step's targets and drop the unavailable ones from the deployment.",
        Category = ActionTypeCategory.HealthCheck,
        Scope = ActionTypeScope.Step,
        TargetKinds = [ActionTargetKind.Server, ActionTargetKind.Ssh, ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling, ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent],
        RunsOn = ActionRunsOn.Server,
        Package = ActionPackageModel.None,
        Properties =
        [
            EnumKey(SpecialVariables.Action.HealthCheckType, "Choose a full health check or a connection test only.", "FullHealthCheck", Value("FullHealthCheck", "Full health check"), Value("ConnectionTest", "Connection test only")),
            EnumKey(SpecialVariables.Action.HealthCheckErrorHandling, "Choose whether an unavailable target fails the deployment or is skipped.", "TreatExceptionsAsErrors", Value("TreatExceptionsAsErrors", "Fail the deployment"), Value("TreatExceptionsAsWarnings", "Skip unavailable targets")),
            EnumKey(SpecialVariables.Action.HealthCheckIncludeMachinesInDeployment, "Choose whether targets found during the check join the deployment; joined targets are not prepared for later steps.", "DoNotAlterMachines", Value("DoNotAlterMachines", "Keep the original targets"), Value("IncludeCheckedMachines", "Include new targets"))
        ],
        Example = new Dictionary<string, string> { [SpecialVariables.Action.HealthCheckType] = "FullHealthCheck" },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
