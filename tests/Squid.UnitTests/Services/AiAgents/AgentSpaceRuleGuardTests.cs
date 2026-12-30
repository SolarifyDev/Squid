using System.Linq;
using System.Reflection;
using Mediator.Net.Contracts;
using Squid.Core.Services.AiAgents;
using Squid.Message.Attributes;
using Squid.Message.Contracts;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>
/// Every message is classified for the AI-agent space rule: it acts in a space (it names one, names resources, or locates one), so an agent's
/// call must land in a concrete space; or it is server-level and keeps the server defaults. The server-level list is pinned: a new message that
/// names neither must be added here on purpose, or given what tells its space, so space data can never slip through as server-level.
/// </summary>
public class AgentSpaceRuleGuardTests
{
    // Users, roles, permissions, API keys, package stores, server settings, the spaces themselves as a list, the server's own jobs, and the
    // contract an AI agent reads before it picks a space (its context, the operation catalog and the step-type catalog), and secret slots (bound
    // to their owner and to the space they were asked for in when they were asked; read or filled by their owner only), and package upload
    // tickets' status (bound to the space when issued; read only by the person they were issued to), and approving or rejecting a plan (bound to the person it was previewed under).
    private static readonly string[] ServerLevel =
    [
        "AdvanceAppSetupCommand",
        "AnswerPackageAdviceCommand",
        "ApprovePlanCommand",
        "CancelAssistantRunCommand",
        "ChangePasswordCommand",
        "CompletePasswordChangeChallengeCommand",
        "ConfirmMfaEnrollmentCommand",
        "ConfirmSelfMfaEnrollmentCommand",
        "CreateApiKeyCommand",
        "CreateAssistantRunnerPairingCommand",
        "CreatePackageStoreCommand",
        "CreateSpaceCommand",
        "CreateUserApiKeyCommand",
        "CreateUserCommand",
        "DeleteApiKeyCommand",
        "DeleteAssistantConversationCommand",
        "DeleteAssistantRunnerCommand",
        "DeleteFinishedAppSetupsCommand",
        "DeletePackageStoreCommand",
        "DeleteUserApiKeyCommand",
        "DescribeOperationRequest",
        "DisableSelfMfaCommand",
        "EnforceBuiltInPackageRetentionCommand",
        "EnforceMachineCleanupCommand",
        "EnforceOctopusImportTemporaryUploadCleanupCommand",
        "GetActionTypeRequest",
        "GetAgentContextRequest",
        "GetAssistantAvailabilityRequest",
        "GetAssistantConversationRequest",
        "GetAssistantEngineSettingsRequest",
        "GetAssistantModelSettingsRequest",
        "GetAssistantRunRequest",
        "GetAuthenticationSettingsRequest",
        "GetCurrentUserRequest",
        "GetMyApiKeysRequest",
        "GetMyMfaStatusRequest",
        "GetMyPermissionsRequest",
        "GetPackageStoreRequest",
        "GetPackageUploadTicketRequest",
        "GetPermissionsRequest",
        "GetProjectTriggerTypeRequest",
        "GetResourceTypesRequest",
        "GetSecretSlotRequest",
        "GetServerCertificateRotationRequest",
        "GetServerConfigurationRequest",
        "GetSpacesRequest",
        "GetTentacleDownloadsRequest",
        "GetUserRoleRequest",
        "GetUserRolesRequest",
        "GetUsersRequest",
        "ListActionTypesRequest",
        "ListApiKeysRequest",
        "ListAssistantModelFormatsRequest",
        "ListAssistantRunnersRequest",
        "ListPackageStoreProvidersRequest",
        "ListPackageStoresRequest",
        "ListPermissionsRequest",
        "ListProjectTriggerTypesRequest",
        "ListSpacesRequest",
        "ListUserApiKeysRequest",
        "ListUserRolesRequest",
        "ListUsersRequest",
        "LoginRequest",
        "PackageStoreListRequest",
        "PackageStoreProviderListRequest",
        "ProcessProjectTriggersCommand",
        "PurgeExpiredMfaRecordsCommand",
        "PurgeIdempotencyRecordsCommand",
        "PurgeSecretSlotsCommand",
        "ReapStaleServerTasksCommand",
        "RecoverInterruptedOctopusImportConfirmationsCommand",
        "RecoverUndispatchedRunbooksCommand",
        "RejectPlanCommand",
        "ResetUserMfaCommand",
        "RevealSecretSlotValueCommand",
        "RotateBootstrapApiKeyCommand",
        "RotateMfaRecoveryCodesCommand",
        "SaveSecretSlotValueCommand",
        "ScanDeploymentTargetAvailabilityCommand",
        "SearchOperationsRequest",
        "SendAssistantMessageCommand",
        "SetDefaultPackageStoreCommand",
        "StartMfaEnrollmentCommand",
        "StartSelfMfaEnrollmentCommand",
        "SweepAppSetupsCommand",
        "SweepOrphanedDataStreamsCommand",
        "SweepPackageAdviceCommand",
        "TestAssistantModelConnectionCommand",
        "TestPackageStoreCommand",
        "TestPackageStoreSettingsCommand",
        "UpdateAssistantEngineSettingsCommand",
        "UpdateAssistantModelSettingsCommand",
        "UpdateAuthenticationSettingsCommand",
        "UpdatePackageStoreCommand",
        "UpdateUserStatusCommand",
        "VerifyMfaChallengeCommand",
        "WaitPackageUploadRequest"
    ];

    [Fact]
    public void ServerLevelMessages_AreExactlyTheListed()
    {
        Messages().Where(t => !AgentSpaceRule.IsSpaceLevel(t)).Select(t => t.Name).Order(StringComparer.Ordinal).ShouldBe(ServerLevel);
    }

    // A space id in a message that is not ISpaceScoped is invisible to the pipe; only [LocatesSpace] lets the agent gate see it.
    [Fact]
    public void ASpaceIdOutsideISpaceScoped_IsDeclaredAsLocatingTheSpace()
    {
        var undeclared = Messages().Where(t => !typeof(ISpaceScoped).IsAssignableFrom(t)).SelectMany(t => t.GetProperties().Where(p => p.Name is "SpaceId" or "SpaceIds" && p.GetCustomAttribute<LocatesSpaceAttribute>() == null).Select(p => $"{t.Name}.{p.Name}")).ToList();

        undeclared.ShouldBeEmpty();
    }

    [Fact]
    public void LocatingProperties_HoldIds()
    {
        var wrong = Messages().SelectMany(t => AgentSpaceRule.LocatorsOf(t).Where(l => l.Property.PropertyType != typeof(int) && l.Property.PropertyType != typeof(int?) && !typeof(IEnumerable<int>).IsAssignableFrom(l.Property.PropertyType)).Select(l => $"{t.Name}.{l.Property.Name}")).ToList();

        wrong.ShouldBeEmpty();
    }

    private static List<Type> Messages() => typeof(MessageSummaryAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && (typeof(ICommand).IsAssignableFrom(t) || typeof(IRequest).IsAssignableFrom(t))).ToList();
}
