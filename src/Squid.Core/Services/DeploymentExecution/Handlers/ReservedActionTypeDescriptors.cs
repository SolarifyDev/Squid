using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// An action type constant with no handler: kept (stored steps and callers may name it) but marked Reserved, so it is hidden from
/// agents and can never be described as runnable.
/// </summary>
public abstract class ReservedActionTypeDescriptor : IActionTypeDescriptor
{
    protected ReservedActionTypeDescriptor(string actionType, string displayName)
    {
        Spec = new ActionTypeSpec
        {
            Type = actionType,
            DisplayName = displayName,
            Summary = "Reserved: no handler exists, so a step of this type cannot run.",
            Category = ActionTypeCategory.Other,
            Scope = ActionTypeScope.Target,
            TargetKinds = [],
            RunsOn = ActionRunsOn.Target,
            Package = ActionPackageModel.None,
            Status = ActionTypeStatus.Reserved
        };
    }

    public ActionTypeSpec Spec { get; }
}

public sealed class HttpRequestActionTypeDescriptor() : ReservedActionTypeDescriptor(SpecialVariables.ActionTypes.HttpRequest, "HTTP Request");

public sealed class DeployReleaseActionTypeDescriptor() : ReservedActionTypeDescriptor(SpecialVariables.ActionTypes.DeployRelease, "Deploy a Release");

public sealed class DeployIngressActionTypeDescriptor() : ReservedActionTypeDescriptor(SpecialVariables.ActionTypes.DeployIngress, "Deploy an Ingress");
