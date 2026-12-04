using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawWakeActionHandler"/>.</summary>
public sealed class OpenClawWakeActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawWake,
        "Wake OpenClaw Session",
        "Send a wake event to OpenClaw.",
        [
            TextKey(SpecialVariables.OpenClaw.PropWakeText, "Enter the wake text."),
            WakeMode,
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropWakeText] = "Deployment finished." });

    public ActionTypeSpec Spec => Definition;
}
