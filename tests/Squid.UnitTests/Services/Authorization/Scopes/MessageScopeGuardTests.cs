using System.Linq;
using System.Reflection;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Guards the declarations the authorization pipeline relies on: a permissioned message that does not say which resources it acts on would
/// be checked at space level only, which silently widens every scoped role. Adding a permissioned message therefore fails here until it
/// either names its resources with [ResourceScope] or is deliberately declared [SpaceLevelResource] (and added to the pinned list below).
/// </summary>
public class MessageScopeGuardTests
{
    private static readonly string[] ResourceIdSuffixes =
    [
        "ProjectId", "ProjectIds", "ProjectGroupId", "ProjectGroupIds", "EnvironmentId", "EnvironmentIds", "ReleaseId", "ReleaseIds", "DeploymentId", "DeploymentIds",
        "ProcessId", "StepId", "ChannelId", "TaskId", "VariableSetId", "VariableSetIds", "MachineId", "MachineIds", "InterruptionId"
    ];

    // One entry per line, keep sorted (ordinal): branches that add or remove different entries then merge cleanly.
    private static readonly string[] PinnedSpaceLevelMessages =
    [
        "AddTeamMemberCommand",
        "AssignRoleToTeamCommand",
        "AutoMachineHealthCheckCommand",
        "ConfirmOctopusImportCommand",
        "ConnectOctopusImportCommand",
        "CreateCertificateCommand",
        "CreateDeploymentAccountCommand",
        "CreateEnvironmentCommand",
        "CreateExternalFeedCommand",
        "CreateLifeCycleCommand",
        "CreateMachinePolicyCommand",
        "CreatePackageStoreCommand",
        "CreateProjectGroupCommand",
        "CreateSpaceCommand",
        "CreateTargetTagCommand",
        "CreateTeamCommand",
        "CreateUserApiKeyCommand",
        "CreateUserCommand",
        "CreateUserRoleCommand",
        "DeleteBuiltInPackageVersionCommand",
        "DeleteCertificatesCommand",
        "DeleteDeploymentAccountsCommand",
        "DeleteExternalFeedsCommand",
        "DeleteLifeCyclesCommand",
        "DeleteMachinePolicyCommand",
        "DeletePackageStoreCommand",
        "DeleteSpaceCommand",
        "DeleteTargetTagCommand",
        "DeleteTargetTagsCommand",
        "DeleteTeamCommand",
        "DeleteUserApiKeyCommand",
        "DeleteUserRoleCommand",
        "EnforceRetentionPolicyCommand",
        "ExtractOctopusImportCommand",
        "FetchOctopusImportHistoryCommand",
        "GenerateKubernetesAgentInstallScriptCommand",
        "GenerateTentacleInstallScriptCommand",
        "GetBuiltInPackageVersionRequest",
        "GetBuiltInRepositoryRetentionRequest",
        "GetBuiltInRepositorySummaryRequest",
        "GetCertificateRequest",
        "GetCertificatesRequest",
        "GetConnectionStatusRequest",
        "GetDeploymentAccountRequest",
        "GetDeploymentAccountsRequest",
        "GetEnvironmentsRequest",
        "GetExternalFeedsRequest",
        "GetLatestKubernetesAgentVersionRequest",
        "GetLifecycleRequest",
        "GetMachinePoliciesRequest",
        "GetMachinePolicyRequest",
        "GetMachinesRequest",
        "GetOctopusImportPreviewRequest",
        "GetOctopusImportProjectsRequest",
        "GetOctopusImportStatusRequest",
        "GetPackageNotesRequest",
        "GetPackageStoreRequest",
        "GetPackageVersionRuleRequest",
        "GetProjectGroupsRequest",
        "GetProjectSummariesRequest",
        "GetProjectsRequest",
        "GetRecipeRecommendationsRequest",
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
        "ListBuiltInPackageVersionsRequest",
        "ListBuiltInPackagesRequest",
        "ListCertificatesRequest",
        "ListDeploymentAccountsRequest",
        "ListEnvironmentsRequest",
        "ListMachinePoliciesRequest",
        "ListMachinesRequest",
        "ListOctopusImportSessionsRequest",
        "ListOctopusServerProjectsRequest",
        "ListPackageStoreProvidersRequest",
        "ListPackageStoresRequest",
        "ListPackageVersionRulesRequest",
        "ListProjectGroupsRequest",
        "ListProjectsRequest",
        "ListTargetTagsRequest",
        "ListUserApiKeysRequest",
        "PreviewBuiltInRepositoryRetentionRequest",
        "ProbeOctopusServerCommand",
        "PushBuiltInPackageCommand",
        "RegisterKubernetesAgentCommand",
        "RegisterTentacleListeningCommand",
        "RegisterTentaclePollingCommand",
        "RemoveRoleFromTeamCommand",
        "RemoveTeamMemberCommand",
        "ReplaceCertificateCommand",
        "RotateBootstrapApiKeyCommand",
        "SaveMachinePolicyCommand",
        "SearchFeedPackageVersionsRequest",
        "SearchFeedPackagesRequest",
        "SelectOctopusImportProjectsCommand",
        "SendOpenClawChatCommand",
        "SetBuiltInRepositoryRetentionCommand",
        "SetDefaultPackageStoreCommand",
        "SetPackageVersionRuleCommand",
        "TestDeploymentAccountCommand",
        "TestDeploymentAccountTargetsCommand",
        "TestExternalFeedCommand",
        "TestPackageStoreCommand",
        "TestPackageStoreSettingsCommand",
        "TestSavedDeploymentAccountCommand",
        "UpdateCertificateCommand",
        "UpdateDeploymentAccountCommand",
        "UpdateExternalFeedCommand",
        "UpdateLifeCycleCommand",
        "UpdateMachinePolicyCommand",
        "UpdatePackageStoreCommand",
        "UpdateRoleScopeCommand",
        "UpdateSpaceCommand",
        "UpdateTeamCommand",
        "UpdateUserRoleCommand",
        "UpdateUserStatusCommand",
        "UploadOctopusImportCommand",
        "ValidateOctopusImportCommand",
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
