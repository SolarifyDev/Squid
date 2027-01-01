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
        "AddProjectRolesCommand",
        "AddTeamMemberCommand",
        "ApprovePlanCommand",
        "AssignRoleToTeamCommand",
        "CancelAppSetupCommand",
        "CancelAssistantRunCommand",
        "CancelFailureAdviceCommand",
        "CancelPackageAdviceCommand",
        "ChangePasswordCommand",
        "CompletePasswordChangeChallengeCommand",
        "ConfirmMfaEnrollmentCommand",
        "ConfirmSelfMfaEnrollmentCommand",
        "CopyAppVersionCommand",
        "CreateAssistantConversationCommand",
        "CreateAssistantRunnerPairingCommand",
        "CreateUserCommand",
        "DeleteAssistantConversationCommand",
        "DeleteAssistantRunnerCommand",
        "DeleteProjectRoleCommand",
        "DeleteTeamRoleAssignmentCommand",
        "DisableSelfMfaCommand",
        "GetAssistantConversationRequest",
        "GetAssistantRunRequest",
        "GetFailureAdviceRequest",
        "ListAssistantConversationsRequest",
        "ListAssistantRunnersRequest",
        "RejectPlanCommand",
        "RemoveRoleFromTeamCommand",
        "RemoveTeamMemberCommand",
        "RequestFailureAdviceCommand",
        "RequestPackageAdviceCommand",
        "ResetUserMfaCommand",
        "RevealSecretSlotValueCommand",
        "RotateBootstrapApiKeyCommand",
        "RotateMfaRecoveryCodesCommand",
        "SaveSecretSlotValueCommand",
        "SendAssistantMessageCommand",
        "StartAppSetupCommand",
        "StartMfaEnrollmentCommand",
        "StartSelfMfaEnrollmentCommand",
        "StoreAppSourceCommand",
        "SubmitInterruptionCommand",
        "TakeResponsibilityCommand",
        "TestAssistantModelConnectionCommand",
        "UpdateAssistantEngineSettingsCommand",
        "UpdateAssistantModelSettingsCommand",
        "UpdateAuthenticationSettingsCommand",
        "UpdateEnvironmentProtectionCommand",
        "UpdateProjectAccessCommand",
        "UpdateProjectRoleCommand",
        "UpdateRoleScopeCommand",
        "UpdateSpaceAgentPolicyCommand",
        "UpdateUserRoleCommand",
        "VerifyMfaChallengeCommand"
    ];

    // A reveal shows a value an AI agent's call produced to its person, in the browser only; approving or rejecting a plan is the person's decision, never the agent's.
    private static readonly string[] InteractiveSessionOnly = ["ApprovePlanCommand", "CancelAssistantRunCommand", "ConfirmSelfMfaEnrollmentCommand", "CreateAssistantConversationCommand", "CreateAssistantRunnerPairingCommand", "DeleteAssistantRunnerCommand", "DisableSelfMfaCommand", "RejectPlanCommand", "ResetUserMfaCommand", "RevealSecretSlotValueCommand", "RotateMfaRecoveryCodesCommand", "SendAssistantMessageCommand", "StartSelfMfaEnrollmentCommand", "UpdateAuthenticationSettingsCommand"];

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

    // A person's own transcripts: the assistant has no need to read its own, and a space that disables AI agents must not be read around through them.
    private static readonly string[] RestrictedReads = ["GetAssistantConversationRequest", "GetAssistantRunRequest", "GetFailureAdviceRequest", "ListAssistantConversationsRequest", "ListAssistantRunnersRequest"];

    // A read changes nothing, so who sends it is decided by permissions alone, except a person's own conversations, and the text a person has to read themselves before it goes to an AI.
    [Fact]
    public void OnlyTheAssistantConversationReads_AndWhatAPersonAgreesToSend_AreRestrictedByCaller()
    {
        var restrictedReads = Messages().Where(t => !typeof(ICommand).IsAssignableFrom(t)).Where(t => MessageMetadata.IsHumanOnly(t) || MessageMetadata.IsInteractiveSessionOnly(t)).Select(t => t.Name).Order(StringComparer.Ordinal).ToList();

        restrictedReads.ShouldBe(RestrictedReads);
    }

    [Fact]
    public void EveryAssistantConversationMessage_IsHumanOnly_AnAiAgentNeverReadsOrChangesATranscript()
    {
        var unrestricted = Messages().Where(t => t.Namespace is "Squid.Message.Commands.Assistant" or "Squid.Message.Requests.Assistant").Where(t => t.Name.Contains("Conversation") || t.Name.Contains("AssistantRun") || t.Name.Contains("AssistantMessage")).Where(t => !MessageMetadata.IsHumanOnly(t)).Select(t => t.Name).ToList();

        unrestricted.ShouldBeEmpty();
    }

    private static List<Type> Messages() => typeof(MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t))).ToList();
}
