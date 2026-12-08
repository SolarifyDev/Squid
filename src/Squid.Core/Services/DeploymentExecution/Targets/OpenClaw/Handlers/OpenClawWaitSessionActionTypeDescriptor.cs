using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawWaitSessionActionHandler"/>.</summary>
public sealed class OpenClawWaitSessionActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawWaitSession,
        "Wait OpenClaw Session",
        "Poll an OpenClaw session until a success or failure pattern matches, or the wait ends.",
        [
            SessionKey,
            StringKey(SpecialVariables.OpenClaw.PropSuccessPattern, "Set a regex that marks the session as succeeded."),
            StringKey(SpecialVariables.OpenClaw.PropFailPattern, "Set a regex that marks the session as failed."),
            IntKey(SpecialVariables.OpenClaw.PropMaxWaitSeconds, "Set the maximum wait in seconds.", "120"),
            IntKey(SpecialVariables.OpenClaw.PropPollSeconds, "Set the polling interval in seconds.", "5"),
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropSuccessPattern] = "done" });

    public ActionTypeSpec Spec => Definition;
}
