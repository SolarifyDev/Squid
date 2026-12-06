using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawInvokeToolActionHandler"/>.</summary>
public sealed class OpenClawInvokeToolActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawInvokeTool,
        "Invoke OpenClaw Tool",
        "Invoke one OpenClaw gateway tool and keep its JSON result in OpenClaw.ResultJson.",
        [
            StringKey(SpecialVariables.OpenClaw.PropTool, "Name the tool to invoke.").Required(),
            StringKey(SpecialVariables.OpenClaw.PropToolAction, "Set the tool action."),
            JsonKey(SpecialVariables.OpenClaw.PropArgsJson, "Set the tool arguments as a JSON object.").WithSchema(PropertySchemas.AnyObject("The tool's arguments, passed to the gateway as they are.")),
            SessionKey,
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropTool] = "sessions_list", [SpecialVariables.OpenClaw.PropToolAction] = "json" });

    public ActionTypeSpec Spec => Definition;
}
