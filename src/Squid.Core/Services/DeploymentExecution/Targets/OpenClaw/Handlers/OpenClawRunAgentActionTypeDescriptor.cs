using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawRunAgentActionHandler"/>.</summary>
public sealed class OpenClawRunAgentActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawRunAgent,
        "Run OpenClaw Agent",
        "Send a message to an OpenClaw agent run.",
        [
            TextKey(SpecialVariables.OpenClaw.PropMessage, "Enter the message for the agent.").Required(),
            AgentId,
            SessionKey,
            WakeMode,
            BoolKey(SpecialVariables.OpenClaw.PropDeliver, "Set True to deliver the reply to the channel.") with { Default = null },
            Channel,
            StringKey(SpecialVariables.OpenClaw.PropTo, "Set the delivery recipient."),
            StringKey(SpecialVariables.OpenClaw.PropAgentName, "Set a display name for the run."),
            Model,
            StringKey(SpecialVariables.OpenClaw.PropThinking, "Set the thinking level."),
            IntKey(SpecialVariables.OpenClaw.PropAgentTimeoutSeconds, "Set the agent run timeout in seconds."),
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropMessage] = "Summarise the deployment." });

    public ActionTypeSpec Spec => Definition;
}
