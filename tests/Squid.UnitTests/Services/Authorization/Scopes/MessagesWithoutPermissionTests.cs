using System.Linq;
using System.Reflection;
using Mediator.Net.Contracts;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Every message that asks for no permission, and what protects it instead. The authorization step lets all of these through, so a new one
/// fails here until somebody has said, and shown, why that is right.
/// </summary>
public class MessagesWithoutPermissionTests
{
    public enum Because
    {
        /// <summary>Works only on what belongs to the caller, found by the caller's own id.</summary>
        OnlyTheCallersOwn,

        /// <summary>Its handler or service asks for the permission itself, because which one depends on what the message says.</summary>
        ChecksInside,

        /// <summary>Describes Squid, the same for every installation, or what the page needs before anybody signs in.</summary>
        SaysNothingAboutTheInstallation,

        /// <summary>Sent by Squid's own jobs; no route takes it.</summary>
        SentOnlyBySquid,

        /// <summary>Tells a signed-in person one setting of a space.</summary>
        OneSettingForAnybodySignedIn
    }

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly Dictionary<string, Because> Pinned = new()
    {
        ["AdvanceAppSetupCommand"] = Because.SentOnlyBySquid,
        ["AnswerPackageAdviceCommand"] = Because.SentOnlyBySquid,
        ["ApplyPlanCommand"] = Because.ChecksInside,
        ["ApprovePlanCommand"] = Because.OnlyTheCallersOwn,
        ["CancelAssistantRunCommand"] = Because.OnlyTheCallersOwn,
        ["ChangePasswordCommand"] = Because.ChecksInside,
        ["CompletePasswordChangeChallengeCommand"] = Because.ChecksInside,
        ["ConfirmMfaEnrollmentCommand"] = Because.ChecksInside,
        ["ConfirmSelfMfaEnrollmentCommand"] = Because.OnlyTheCallersOwn,
        ["CreateApiKeyCommand"] = Because.OnlyTheCallersOwn,
        ["CreateAssistantConversationCommand"] = Because.OnlyTheCallersOwn,
        ["CreateAssistantRunnerPairingCommand"] = Because.OnlyTheCallersOwn,
        ["CreatePlanRequest"] = Because.ChecksInside,
        ["DeleteApiKeyCommand"] = Because.OnlyTheCallersOwn,
        ["DeleteAssistantConversationCommand"] = Because.OnlyTheCallersOwn,
        ["DeleteAssistantRunnerCommand"] = Because.OnlyTheCallersOwn,
        ["DeleteFinishedAppSetupsCommand"] = Because.SentOnlyBySquid,
        ["DescribeOperationRequest"] = Because.SaysNothingAboutTheInstallation,
        ["DisableSelfMfaCommand"] = Because.OnlyTheCallersOwn,
        ["EnforceBuiltInPackageRetentionCommand"] = Because.SentOnlyBySquid,
        ["EnforceMachineCleanupCommand"] = Because.SentOnlyBySquid,
        ["EnforceOctopusImportTemporaryUploadCleanupCommand"] = Because.SentOnlyBySquid,
        ["GetActionTypeRequest"] = Because.SaysNothingAboutTheInstallation,
        ["GetAgentContextRequest"] = Because.OnlyTheCallersOwn,
        ["GetAssistantAvailabilityRequest"] = Because.OneSettingForAnybodySignedIn,
        ["GetAssistantConversationRequest"] = Because.OnlyTheCallersOwn,
        ["GetAssistantRunRequest"] = Because.OnlyTheCallersOwn,
        ["GetCurrentUserRequest"] = Because.OnlyTheCallersOwn,
        ["GetMyApiKeysRequest"] = Because.OnlyTheCallersOwn,
        ["GetMyMfaStatusRequest"] = Because.OnlyTheCallersOwn,
        ["GetMyPermissionsRequest"] = Because.OnlyTheCallersOwn,
        ["GetPackageUploadTicketRequest"] = Because.OnlyTheCallersOwn,
        ["GetPermissionsRequest"] = Because.SaysNothingAboutTheInstallation,
        ["GetProjectTriggerTypeRequest"] = Because.SaysNothingAboutTheInstallation,
        ["GetResourceTypesRequest"] = Because.SaysNothingAboutTheInstallation,
        ["GetSecretSlotRequest"] = Because.OnlyTheCallersOwn,
        ["GetServerConfigurationRequest"] = Because.OneSettingForAnybodySignedIn,
        ["GetSpaceAgentPolicyRequest"] = Because.OneSettingForAnybodySignedIn,
        ["ListActionTypesRequest"] = Because.SaysNothingAboutTheInstallation,
        ["ListAssistantConversationsRequest"] = Because.OnlyTheCallersOwn,
        ["ListAssistantRunnersRequest"] = Because.OnlyTheCallersOwn,
        ["ListPendingPlanApprovalsRequest"] = Because.OnlyTheCallersOwn,
        ["ListPermissionsRequest"] = Because.SaysNothingAboutTheInstallation,
        ["ListProjectTriggerTypesRequest"] = Because.SaysNothingAboutTheInstallation,
        ["LoginRequest"] = Because.ChecksInside,
        ["ProcessProjectTriggersCommand"] = Because.SentOnlyBySquid,
        ["PurgeExpiredMfaRecordsCommand"] = Because.SentOnlyBySquid,
        ["PurgeIdempotencyRecordsCommand"] = Because.SentOnlyBySquid,
        ["PurgeSecretSlotsCommand"] = Because.SentOnlyBySquid,
        ["ReapStaleServerTasksCommand"] = Because.SentOnlyBySquid,
        ["RecoverInterruptedOctopusImportConfirmationsCommand"] = Because.SentOnlyBySquid,
        ["RecoverUndispatchedRunbooksCommand"] = Because.SentOnlyBySquid,
        ["RejectPlanCommand"] = Because.OnlyTheCallersOwn,
        ["RevealSecretSlotValueCommand"] = Because.OnlyTheCallersOwn,
        ["RotateMfaRecoveryCodesCommand"] = Because.OnlyTheCallersOwn,
        ["SaveSecretSlotValueCommand"] = Because.OnlyTheCallersOwn,
        ["ScanDeploymentTargetAvailabilityCommand"] = Because.SentOnlyBySquid,
        ["SearchOperationsRequest"] = Because.SaysNothingAboutTheInstallation,
        ["SendAssistantMessageCommand"] = Because.OnlyTheCallersOwn,
        ["StartMfaEnrollmentCommand"] = Because.ChecksInside,
        ["StartSelfMfaEnrollmentCommand"] = Because.OnlyTheCallersOwn,
        ["SweepAppSetupsCommand"] = Because.SentOnlyBySquid,
        ["SweepOrphanedDataStreamsCommand"] = Because.SentOnlyBySquid,
        ["SweepPackageAdviceCommand"] = Because.SentOnlyBySquid,
        ["VerifyMfaChallengeCommand"] = Because.ChecksInside,
        ["WaitPackageUploadRequest"] = Because.OnlyTheCallersOwn
    };

    [Fact]
    public void MessagesWithoutPermission_AreExactlyThePinnedOnes()
    {
        WithoutPermission().Except(Pinned.Keys).ShouldBeEmpty("a message without [RequiresPermission] is let through for everybody: give it one, or say here what protects it");
        Pinned.Keys.Except(WithoutPermission()).ShouldBeEmpty("no longer without a permission, or gone");
        Pinned.Keys.ToArray().ShouldBe(Pinned.Keys.OrderBy(name => name, StringComparer.Ordinal).ToArray(), customMessage: "one entry per line, sorted ordinally, so parallel additions merge cleanly");
    }

    private static List<string> WithoutPermission() => typeof(RequiresPermissionAttribute).Assembly.GetTypes().Where(IsMessage).Where(type => !type.GetCustomAttributes<RequiresPermissionAttribute>(true).Any()).Select(type => type.Name).ToList();

    private static bool IsMessage(Type type) => type is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(type) || typeof(IRequest).IsAssignableFrom(type));
}
