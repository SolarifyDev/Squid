using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of ChannelController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, an update (which, without an id in its model, adds a channel), permission denials — compared with what the
/// unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds,
/// the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class ChannelLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ChannelLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ChannelLegacyResponsesPinnedE2ETests> _fixture;

    public ChannelLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ChannelLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var project = await PinnedProject.CreateAsync(_fixture, owner, "pinned-project");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(project));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(project));
    }

    private static IEnumerable<LegacyPin> OwnerScript(PinnedProject project)
    {
        var channel = $"{{\"name\":\"pinned-channel\",\"description\":\"pinned\",\"projectId\":{project.ProjectId},\"lifecycleId\":{project.LifecycleId},\"spaceId\":1,\"slug\":\"pinned-channel\",\"isDefault\":false}}";
        var renamed = channel.Replace("pinned-channel", "pinned-renamed");

        yield return new LegacyPin("GET", $"/api/channels/list?projectId={project.ProjectId}&pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"channels":[{"id":1,"name":"Default","description":null,"projectId":1,"lifecycleId":null,"spaceId":1,"slug":"default","isDefault":true}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/create", $"{{\"channel\":{channel}}}", Ok + """ {"data":{"id":2,"name":"pinned-channel","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-channel","isDefault":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/update", $"{{\"id\":2,\"channel\":{renamed}}}", Ok + """ {"data":{"id":3,"name":"pinned-renamed","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-renamed","isDefault":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/channels/list?pageIndex=1&pageSize=10&keyword=renamed", null, Ok + """ {"data":{"count":1,"channels":[{"id":3,"name":"pinned-renamed","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-renamed","isDefault":false}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/channels/list", null, Ok + """ {"data":{"count":3,"channels":[{"id":3,"name":"pinned-renamed","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-renamed","isDefault":false},{"id":2,"name":"pinned-channel","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-channel","isDefault":false},{"id":1,"name":"Default","description":null,"projectId":1,"lifecycleId":null,"spaceId":1,"slug":"default","isDefault":true}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/delete", "{\"ids\":[2,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/channels/list?projectId={project.ProjectId}&pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":2,"channels":[{"id":3,"name":"pinned-renamed","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-renamed","isDefault":false},{"id":1,"name":"Default","description":null,"projectId":1,"lifecycleId":null,"spaceId":1,"slug":"default","isDefault":true}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(PinnedProject project)
    {
        yield return new LegacyPin("GET", $"/api/channels/list?projectId={project.ProjectId}&pageIndex=1&pageSize=1", null, Ok + """ {"data":{"count":2,"channels":[{"id":3,"name":"pinned-renamed","description":"pinned","projectId":1,"lifecycleId":1,"spaceId":1,"slug":"pinned-renamed","isDefault":false}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/create", $"{{\"channel\":{{\"name\":\"denied\",\"projectId\":{project.ProjectId},\"spaceId\":1,\"slug\":\"denied\"}}}}", Ok + """ {"msg":"Permission denied: ChannelCreate. Permission ChannelCreate not granted to user Missing permission 'ChannelCreate'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'ChannelCreate' to their existing role.","code":403,"missingPermission":"ChannelCreate","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/update", $"{{\"id\":1,\"channel\":{{\"name\":\"denied\",\"projectId\":{project.ProjectId},\"spaceId\":1,\"slug\":\"denied\"}}}}", Ok + """ {"msg":"Permission denied: ChannelEdit. Permission ChannelEdit not granted to user Missing permission 'ChannelEdit'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'ChannelEdit' to their existing role.","code":403,"missingPermission":"ChannelEdit","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/channels/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: ChannelDelete. Permission ChannelDelete not granted to user Missing permission 'ChannelDelete'. Built-in roles that grant it: Space Owner, Project Contributor. Assign one of these roles to the API key user, or add 'ChannelDelete' to their existing role.","code":403,"missingPermission":"ChannelDelete","suggestedRoles":["Space Owner","Project Contributor"],"errorKind":null,"fieldErrors":null}""");
    }
}
