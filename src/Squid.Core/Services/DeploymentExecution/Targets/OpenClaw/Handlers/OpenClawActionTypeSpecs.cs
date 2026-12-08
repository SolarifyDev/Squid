using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Shared pieces of the OpenClaw action type specs; the keys are read by <c>OpenClawExecutionStrategy</c>.</summary>
internal static class OpenClawActionTypeSpecs
{
    internal static readonly PropertySpec TimeoutSeconds = IntKey(SpecialVariables.OpenClaw.PropTimeoutSeconds, "Set the request timeout in seconds; unset uses the step timeout, else 30.");

    internal static readonly PropertySpec SessionKey = StringKey(SpecialVariables.OpenClaw.PropSessionKey, "Set the session key; unset uses the target's session key.");

    internal static readonly PropertySpec AgentId = StringKey(SpecialVariables.OpenClaw.PropAgentId, "Set the OpenClaw agent id.");

    internal static readonly PropertySpec Model = StringKey(SpecialVariables.OpenClaw.PropModel, "Override the model.");

    internal static readonly PropertySpec Channel = StringKey(SpecialVariables.OpenClaw.PropChannel, "Set the delivery channel.");

    internal static readonly PropertySpec WakeMode = StringKey(SpecialVariables.OpenClaw.PropWakeMode, "Set the wake mode, for example now or next-heartbeat.");

    internal static readonly PropertySpec SourceVariable = StringKey(SpecialVariables.OpenClaw.PropSourceVariable, "Name the variable holding the JSON to read.") with { Default = SpecialVariables.OpenClaw.ResultJson };

    internal static ActionTypeSpec OpenClawSpec(string type, string displayName, string summary, IReadOnlyList<PropertySpec> properties, IReadOnlyDictionary<string, string> example) => new()
    {
        Type = type,
        DisplayName = displayName,
        Summary = summary,
        Category = ActionTypeCategory.OpenClaw,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.OpenClaw],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.None,
        Properties = properties,
        Example = example,
        Status = ActionTypeStatus.Supported
    };
}
