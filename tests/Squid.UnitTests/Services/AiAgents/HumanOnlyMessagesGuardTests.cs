using System.Linq;
using Mediator.Net.Contracts;
using Squid.Core.Services.Messaging;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>
/// Pins which messages AI agents may never send and which only a person signed in interactively may send. Adding or removing one changes what
/// an agent can do on the server, so it must be a deliberate edit of this list, not a side effect.
/// </summary>
public class HumanOnlyMessagesGuardTests
{
    // An agent must not answer its own guided failure or manual intervention, unprotect an environment, change who holds which permission,
    // rotate the install key or change a password.
    private static readonly string[] HumanOnly =
    [
        "AddTeamMemberCommand",
        "ApprovePlanCommand",
        "AssignRoleToTeamCommand",
        "CancelAssistantRunCommand",
        "ChangePasswordCommand",
        "CreateAssistantConversationCommand",
        "CreateUserCommand",
        "DeleteTeamRoleAssignmentCommand",
        "RejectPlanCommand",
        "RemoveRoleFromTeamCommand",
        "RemoveTeamMemberCommand",
        "RevealSecretSlotValueCommand",
        "RotateBootstrapApiKeyCommand",
        "SaveSecretSlotValueCommand",
        "SendAssistantMessageCommand",
        "SubmitInterruptionCommand",
        "TakeResponsibilityCommand",
        "TestAssistantModelConnectionCommand",
        "UpdateAssistantModelSettingsCommand",
        "UpdateEnvironmentProtectionCommand",
        "UpdateRoleScopeCommand",
        "UpdateSpaceAgentPolicyCommand",
        "UpdateUserRoleCommand"
    ];

    // A reveal shows a value an AI agent's call produced to its person, in the browser only; approving or rejecting a plan is the person's decision, never the agent's.
    private static readonly string[] InteractiveSessionOnly = ["ApprovePlanCommand", "CancelAssistantRunCommand", "CreateAssistantConversationCommand", "RejectPlanCommand", "RevealSecretSlotValueCommand", "SendAssistantMessageCommand"];

    [Fact]
    public void HumanOnlyMessages_AreExactlyTheListed()
    {
        Messages().Where(MessageMetadata.IsHumanOnly).Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe(HumanOnly);
    }

    [Fact]
    public void InteractiveSessionOnlyMessages_AreExactlyTheListed()
    {
        Messages().Where(MessageMetadata.IsInteractiveSessionOnly).Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe(InteractiveSessionOnly);
    }

    [Fact]
    public void OnlyCommands_AreRestrictedByCaller()
    {
        var restrictedReads = Messages().Where(t => !typeof(ICommand).IsAssignableFrom(t)).Where(t => MessageMetadata.IsHumanOnly(t) || MessageMetadata.IsInteractiveSessionOnly(t)).Select(t => t.Name).ToList();

        restrictedReads.ShouldBeEmpty("a read changes nothing, so who sends it is decided by permissions alone");
    }

    private static List<Type> Messages() => typeof(MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t))).ToList();
}
