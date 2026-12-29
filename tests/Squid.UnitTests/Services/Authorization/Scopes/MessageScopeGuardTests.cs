using System.Linq;
using System.Reflection;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Guards the declarations the authorization pipeline relies on. Every id of a resource that belongs to a space is declared with
/// [ResourceScope], whether its kind also sits in projects and environments (a project, a release) or only in a space (an account, a feed, a
/// lifecycle, a team, a machine policy): the pipeline evaluates the permission in that resource's space, so an
/// undeclared id would let a caller reach another space. [SpaceLevelResource] therefore means the message carries no such id at all (it creates, lists, or acts on the space or on global
/// things). Adding a permissioned message fails here until it does one or the other (and a space-level one is added to the pinned list below).
/// </summary>
public class MessageScopeGuardTests
{
    private static readonly string[] ResourceIdSuffixes =
    [
        "ProjectId", "ProjectIds", "ProjectGroupId", "ProjectGroupIds", "EnvironmentId", "EnvironmentIds", "ReleaseId", "ReleaseIds", "DeploymentId", "DeploymentIds",
        "ProcessId", "StepId", "ChannelId", "TaskId", "VariableSetId", "VariableSetIds", "MachineId", "MachineIds", "InterruptionId",
        "LifecycleId", "AccountId", "CertificateId", "FeedId", "MachinePolicyId", "TeamId", "ScopedUserRoleId", "LibraryVariableSetId", "LibraryVariableSetIds",
        "RunbookId", "RunbookRunId"
    ];

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] PinnedSpaceLevelMessages =
    [
        "AutoMachineHealthCheckCommand",
        "BuiltInPackageListRequest",
        "BuiltInPackageVersionListRequest",
        "ConfirmOctopusImportCommand",
        "ConnectOctopusImportCommand",
        "CreateCertificateCommand",
        "CreateDeploymentAccountCommand",
        "CreateEnvironmentCommand",
        "CreateExternalFeedCommand",
        "CreateLifeCycleCommand",
        "CreatePackageStoreCommand",
        "CreatePackageUploadTicketCommand",
        "CreateProjectGroupCommand",
        "CreateSpaceCommand",
        "CreateTargetTagCommand",
        "CreateTeamCommand",
        "CreateUserApiKeyCommand",
        "CreateUserCommand",
        "CreateUserRoleCommand",
        "DeleteBuiltInPackageVersionCommand",
        "DeletePackageStoreCommand",
        "DeleteSpaceCommand",
        "DeleteTargetTagCommand",
        "DeleteUserApiKeyCommand",
        "DeleteUserRoleCommand",
        "EnforceRetentionPolicyCommand",
        "ExternalFeedListRequest",
        "ExtractOctopusImportCommand",
        "FetchOctopusImportHistoryCommand",
        "GenerateKubernetesAgentInstallScriptCommand",
        "GenerateTentacleInstallScriptCommand",
        "GetAppRunRetentionRequest",
        "GetAppServersRequest",
        "GetAppsRequest",
        "GetAssistantEngineSettingsRequest",
        "GetAssistantModelSettingsRequest",
        "GetAuthenticationSettingsRequest",
        "GetBuiltInPackageVersionRequest",
        "GetBuiltInRepositoryRetentionRequest",
        "GetBuiltInRepositorySummaryRequest",
        "GetCertificatesRequest",
        "GetConnectionStatusRequest",
        "GetDeploymentAccountsRequest",
        "GetEnvironmentsRequest",
        "GetExternalFeedRequest",
        "GetExternalFeedsRequest",
        "GetLatestKubernetesAgentVersionRequest",
        "GetLifecycleRequest",
        "GetMachinePoliciesRequest",
        "GetMachinesRequest",
        "GetOctopusImportPreviewRequest",
        "GetOctopusImportProjectsRequest",
        "GetOctopusImportStatusRequest",
        "GetPackageAdviceRequest",
        "GetPackageStoreRequest",
        "GetProjectGroupsRequest",
        "GetProjectSummariesRequest",
        "GetProjectsRequest",
        "GetRecipeRecommendationsRequest",
        "GetServerCertificateRotationRequest",
        "GetSpaceManagersRequest",
        "GetSpaceRequest",
        "GetSpacesRequest",
        "GetTargetTagsRequest",
        "GetTeamMembersRequest",
        "GetTeamRequest",
        "GetTeamRolesRequest",
        "GetTeamsRequest",
        "GetTentacleDownloadsRequest",
        "GetUserRoleRequest",
        "GetUserRolesRequest",
        "GetUsersRequest",
        "ListApiKeysRequest",
        "ListAppSetupsRequest",
        "ListAssistantModelFormatsRequest",
        "ListBuiltInPackageVersionsRequest",
        "ListBuiltInPackagesRequest",
        "ListCertificatesRequest",
        "ListDeploymentAccountsRequest",
        "ListEnvironmentsRequest",
        "ListLifecyclesRequest",
        "ListMachinePoliciesRequest",
        "ListMachinesRequest",
        "ListOctopusImportSessionsRequest",
        "ListOctopusServerProjectsRequest",
        "ListPackageStoreProvidersRequest",
        "ListPackageStoresRequest",
        "ListProjectGroupsRequest",
        "ListProjectsRequest",
        "ListSpacesRequest",
        "ListTargetTagsRequest",
        "ListTeamsRequest",
        "ListUserApiKeysRequest",
        "ListUserRolesRequest",
        "ListUsersRequest",
        "PackageStoreListRequest",
        "PackageStoreProviderListRequest",
        "PreviewBuiltInRepositoryRetentionRequest",
        "ProbeOctopusServerCommand",
        "PushBuiltInPackageCommand",
        "RegisterKubernetesAgentCommand",
        "RegisterTentacleListeningCommand",
        "RegisterTentaclePollingCommand",
        "ResetUserMfaCommand",
        "RevokeTargetEnrollmentTicketCommand",
        "RotateBootstrapApiKeyCommand",
        "SaveAppRunRetentionCommand",
        "SelectOctopusImportProjectsCommand",
        "SendOpenClawChatCommand",
        "SetBuiltInRepositoryRetentionCommand",
        "SetDefaultPackageStoreCommand",
        "TestAssistantModelConnectionCommand",
        "TestDeploymentAccountCommand",
        "TestPackageStoreCommand",
        "TestPackageStoreSettingsCommand",
        "UpdateAssistantEngineSettingsCommand",
        "UpdateAssistantModelSettingsCommand",
        "UpdateAuthenticationSettingsCommand",
        "UpdatePackageStoreCommand",
        "UpdateSpaceAgentPolicyCommand",
        "UpdateSpaceCommand",
        "UpdateUserRoleCommand",
        "UpdateUserStatusCommand",
        "UploadOctopusImportCommand",
        "UploadPackageWithTicketCommand",
        "ValidateOctopusImportCommand",
        "WaitOctopusImportRequest"
    ];

    public static TheoryData<string> PermissionedMessageNames => new(PermissionedMessages().Select(t => t.Name));

    [Fact]
    public void PermissionedMessages_AreDiscovered()
    {
        PermissionedMessages().Count.ShouldBeGreaterThan(150, customMessage: "the reflection scan must see every [RequiresPermission] message in Squid.Message");
    }

    [Theory]
    [MemberData(nameof(PermissionedMessageNames))]
    public void PermissionedMessage_DeclaresExactlyOneWayItIsScoped(string messageName)
    {
        var type = MessageType(messageName);
        var scoped = MessageScopeDeclarations.For(type).Count > 0;
        var spaceLevel = type.GetCustomAttribute<SpaceLevelResourceAttribute>();

        (scoped || spaceLevel != null).ShouldBeTrue($"{messageName} carries [RequiresPermission] but neither names its resources with [ResourceScope] nor is declared [SpaceLevelResource]; without one a scoped role is treated as space-wide on it");
        (scoped && spaceLevel != null).ShouldBeFalse($"{messageName} is declared [SpaceLevelResource] but also names [ResourceScope] properties; pick one");

        if (spaceLevel != null) spaceLevel.Reason.ShouldNotBeNullOrWhiteSpace($"{messageName}: [SpaceLevelResource] needs a reason");
    }

    [Fact]
    public void SpaceLevelMessages_AreExactlyThePinnedList()
    {
        var actual = PermissionedMessages().Where(t => t.GetCustomAttribute<SpaceLevelResourceAttribute>() != null).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        actual.ShouldBe(PinnedSpaceLevelMessages.OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "declaring a permissioned message space-level exempts it from every project/environment/project group scope: update the pinned list deliberately");
    }

    // An import reads what the space holds and writes over it, without naming a project: every step of it, and nothing else, needs a role that reaches every project.
    [Fact]
    public void MessagesActingOnEveryProject_AreExactlyTheStepsOfAnImport()
    {
        var actual = PermissionedMessages().Where(t => t.GetCustomAttribute<SpaceLevelResourceAttribute>()?.ActsOnEveryProject == true).ToList();

        actual.ShouldNotBeEmpty();
        actual.ShouldBe(PermissionedMessages().Where(t => t.Namespace!.EndsWith(".OctopusImport", StringComparison.Ordinal)), ignoreOrder: true);
    }

    [Fact]
    public void PinnedSpaceLevelMessages_IsSortedWithoutDuplicates()
    {
        PinnedSpaceLevelMessages.ShouldBe(PinnedSpaceLevelMessages.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray(), customMessage: "one entry per line, sorted ordinally, so parallel additions merge cleanly");
    }

    [Theory]
    [MemberData(nameof(PermissionedMessageNames))]
    public void ResourceIdLikeProperty_IsScopedOrExemptWithReason(string messageName)
    {
        var type = MessageType(messageName);
        var undeclared = new List<string>();

        CollectUndeclaredIds(type, string.Empty, 0, IsSpaceLevel(type), undeclared);

        undeclared.ShouldBeEmpty($"{messageName} holds resource ids that are neither [ResourceScope] nor [ResourceScopeExempt(reason)]");
    }

    [Theory]
    [MemberData(nameof(PermissionedMessageNames))]
    public void ResourceScopeDeclarations_AreValid(string messageName)
    {
        Should.NotThrow(() => MessageScopeDeclarations.For(MessageType(messageName)));
    }

    private static List<Type> PermissionedMessages() => typeof(RequiresPermissionAttribute).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && t.GetCustomAttributes<RequiresPermissionAttribute>().Any()).ToList();

    private static Type MessageType(string name) => PermissionedMessages().Single(t => t.Name == name);

    private static bool IsSpaceLevel(Type type) => type.GetCustomAttribute<SpaceLevelResourceAttribute>() != null;

    private static void CollectUndeclaredIds(Type type, string path, int depth, bool spaceLevel, List<string> undeclared)
    {
        foreach (var property in MessageScopeDeclarations.ScannableProperties(type))
        {
            if (IsResourceIdLike(property, depth, spaceLevel) && !IsDeclared(property)) undeclared.Add(path + property.Name);

            var modelType = MessageScopeDeclarations.ElementTypeOf(property.PropertyType) ?? property.PropertyType;

            if (depth < MessageScopeDeclarations.MaxDepth && MessageScopeDeclarations.IsMessageModel(modelType)) CollectUndeclaredIds(modelType, $"{path}{property.Name}.", depth + 1, spaceLevel, undeclared);
        }
    }

    // Named resource ids anywhere; the message's own Id/Ids too unless the whole message is space-level (then they name the space-level resource).
    private static bool IsResourceIdLike(PropertyInfo property, int depth, bool spaceLevel)
    {
        if (!IsIntId(property.PropertyType)) return false;
        if (ResourceIdSuffixes.Any(suffix => property.Name.EndsWith(suffix, StringComparison.Ordinal))) return true;

        return depth == 0 && !spaceLevel && property.Name is "Id" or "Ids";
    }

    private static bool IsIntId(Type type)
    {
        var element = MessageScopeDeclarations.ElementTypeOf(type) ?? type;

        return element == typeof(int) || element == typeof(int?);
    }

    private static bool IsDeclared(PropertyInfo property)
    {
        if (property.GetCustomAttribute<ResourceScopeAttribute>() != null) return true;

        var exempt = property.GetCustomAttribute<ResourceScopeExemptAttribute>();

        return exempt != null && !string.IsNullOrWhiteSpace(exempt.Reason);
    }
}
