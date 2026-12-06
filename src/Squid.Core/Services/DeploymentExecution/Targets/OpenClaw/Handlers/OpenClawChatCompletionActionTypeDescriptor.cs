using Squid.Core.Services.Http.Clients;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawChatCompletionActionHandler"/>.</summary>
public sealed class OpenClawChatCompletionActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawChatCompletion,
        "OpenClaw Chat Completion",
        "Send a chat completion request to OpenClaw and keep the reply in OpenClaw.ChatResponse.",
        [
            TextKey(SpecialVariables.OpenClaw.PropPrompt, "Enter the user prompt."),
            TextKey(SpecialVariables.OpenClaw.PropSystemPrompt, "Enter the system prompt."),
            JsonKey(SpecialVariables.OpenClaw.PropMessagesJson, "List prior messages as JSON: [{\"role\":\"...\",\"content\":\"...\"}].").WithSchema(PropertySchemas.ArrayOf(PropertySchemas.FromModel(typeof(OpenClawChatMessage), OpenClawExecutionStrategy.ModelJson))),
            AgentId,
            Model,
            SessionKey,
            Channel,
            StringKey(SpecialVariables.OpenClaw.PropUser, "Set the user id sent with the request."),
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropPrompt] = "Summarise the deployment." });

    public ActionTypeSpec Spec => Definition;
}
