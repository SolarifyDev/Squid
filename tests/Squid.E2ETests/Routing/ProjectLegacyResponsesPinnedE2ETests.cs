using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of ProjectController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, a permission denial — compared with what the unmodified controller on main answered to the same script
/// (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and
/// write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ProjectLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ProjectLegacyResponsesPinnedE2ETests> _fixture;

    public ProjectLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ProjectLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var (groupId, lifecycleId) = await SeedAsync();

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(groupId, lifecycleId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(groupId, lifecycleId));
    }

    private static IEnumerable<LegacyPin> OwnerScript(int groupId, int lifecycleId)
    {
        var project = $"{{\"name\":\"pinned-project\",\"projectGroupId\":{groupId},\"lifecycleId\":{lifecycleId},\"json\":\"{{}}\",\"spaceId\":1}}";

        yield return new LegacyPin("GET", "/api/projects/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"projects":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/create", $"{{\"project\":{project}}}", Ok + """ {"data":{"id":1,"name":"pinned-project","slug":"pinned-project","isDisabled":false,"variableSetId":1,"deploymentProcessId":1,"projectGroupId":1,"lifecycleId":1,"autoCreateRelease":false,"json":"{}","includedLibraryVariableSetIds":[],"discreteChannelRelease":false,"clonedFromProjectId":null,"spaceId":1,"lastModifiedDate":"<timestamp>","allowIgnoreChannelRules":false,"defaultChannelId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/detail/1", null, Ok + """ {"data":{"id":1,"name":"pinned-project","slug":"pinned-project","isDisabled":false,"variableSetId":1,"deploymentProcessId":1,"projectGroupId":1,"lifecycleId":1,"autoCreateRelease":false,"json":"{}","includedLibraryVariableSetIds":[],"discreteChannelRelease":false,"clonedFromProjectId":null,"spaceId":1,"lastModifiedDate":"<timestamp>","allowIgnoreChannelRules":false,"defaultChannelId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/detail/987654", null, Ok + """ {"msg":"Project 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/update", $"{{\"id\":1,\"project\":{project.Replace("\"name\":\"pinned-project\"", "\"name\":\"pinned-renamed\",\"slug\":\"pinned-renamed\"")}}}", Ok + """ {"data":{"id":1,"name":"pinned-renamed","slug":"pinned-renamed","isDisabled":false,"variableSetId":1,"deploymentProcessId":1,"projectGroupId":1,"lifecycleId":1,"autoCreateRelease":false,"json":"{}","includedLibraryVariableSetIds":[],"discreteChannelRelease":false,"clonedFromProjectId":null,"spaceId":1,"lastModifiedDate":"<timestamp>","allowIgnoreChannelRules":false,"defaultChannelId":1},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/update", $"{{\"id\":987654,\"project\":{project}}}", Ok + """ {"msg":"Project 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/1/deployment-settings", null, Ok + """ {"data":{"transientDeploymentTargets":{"unavailableDeploymentTargets":"FailDeployment","unhealthyDeploymentTargets":"Exclude"}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/987654/deployment-settings", null, Ok + """ {"msg":"Project 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/1/deployment-settings", "{\"deploymentSettings\":{\"transientDeploymentTargets\":{\"unavailableDeploymentTargets\":1,\"unhealthyDeploymentTargets\":1}}}", Ok + """ {"data":{"transientDeploymentTargets":{"unavailableDeploymentTargets":"FailDeployment","unhealthyDeploymentTargets":"DoNotExclude"}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/987654/deployment-settings", "{\"deploymentSettings\":{}}", Ok + """ {"msg":"Project 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/summaries", null, Ok + """ {"data":{"groups":[{"id":1,"name":"pinned-group","description":"","slug":"pinned-group","projects":[{"id":1,"name":"pinned-renamed","slug":"pinned-renamed","isDisabled":false,"variableSetId":1,"deploymentProcessId":1,"projectGroupId":1,"lifecycleId":1,"autoCreateRelease":false,"json":"{}","includedLibraryVariableSetIds":[],"discreteChannelRelease":false,"clonedFromProjectId":null,"spaceId":1,"lastModifiedDate":"<timestamp>","allowIgnoreChannelRules":false,"defaultChannelId":1}],"environmentIds":[]}],"environments":[],"items":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/1/progression", null, Ok + """ {"data":{"environments":[],"channelEnvironments":{"1":[]},"releases":[],"channelReleaseCounts":{"1":0}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/987654/progression", null, Ok + """ {"data":{"environments":[],"channelEnvironments":{},"releases":[],"channelReleaseCounts":{}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/list?pageIndex=1&pageSize=10&keyword=renamed", null, Ok + """ {"data":{"count":1,"projects":[{"id":1,"name":"pinned-renamed","slug":"pinned-renamed","isDisabled":false,"variableSetId":1,"deploymentProcessId":1,"projectGroupId":1,"lifecycleId":1,"autoCreateRelease":false,"json":"{}","includedLibraryVariableSetIds":[],"discreteChannelRelease":false,"clonedFromProjectId":null,"spaceId":1,"lastModifiedDate":"<timestamp>","allowIgnoreChannelRules":false,"defaultChannelId":1}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/delete", "{\"ids\":[1,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/projects/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"projects":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(int groupId, int lifecycleId)
    {
        yield return new LegacyPin("POST", "/api/projects/create", $"{{\"project\":{{\"name\":\"denied\",\"projectGroupId\":{groupId},\"lifecycleId\":{lifecycleId},\"spaceId\":1}}}}", Ok + """ {"msg":"Permission denied: ProjectCreate. Permission ProjectCreate not granted to user Missing permission 'ProjectCreate'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'ProjectCreate' to their existing role.","code":403,"missingPermission":"ProjectCreate","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/projects/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: ProjectDelete. Permission ProjectDelete not granted to user Missing permission 'ProjectDelete'. Built-in roles that grant it: Space Owner. Assign one of these roles to the API key user, or add 'ProjectDelete' to their existing role.","code":403,"missingPermission":"ProjectDelete","suggestedRoles":["Space Owner"],"errorKind":null,"fieldErrors":null}""");
    }

    private async Task<(int GroupId, int LifecycleId)> SeedAsync()
    {
        var group = new ProjectGroup { Name = "pinned-group", Slug = "pinned-group", Description = string.Empty, SpaceId = 1 };
        var lifecycle = new Lifecycle { Name = "pinned-lifecycle", Slug = "pinned-lifecycle", SpaceId = 1 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(group).ConfigureAwait(false);
            await repository.InsertAsync(lifecycle).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return (group.Id, lifecycle.Id);
    }
}
