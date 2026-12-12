using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Routing;

[Trait("Category", "E2E")]
public class RunbookApiE2ETests(ApiHostE2EFixture<RunbookApiE2ETests> fixture)
    : IClassFixture<ApiHostE2EFixture<RunbookApiE2ETests>>
{
    [Fact]
    public async Task Create_AcceptsSpaceHeaderAndKeepsOwnedVariableSetOutOfGenericApi()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-{Guid.NewGuid():N}");

        var create = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/runbooks/create",
            new { runbook = new { projectId = project.ProjectId, name = "HTTP Runbook" } });
        create.Code.ShouldBe(200, create.Raw);
        create.Data!["spaceId"]!.GetValue<int>().ShouldBe(1);
        var variableSetId = create.Data!["variableSetId"]!.GetValue<int>();

        var list = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/variable-sets");
        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        var visibleIds = ((JsonArray)list.Data!["items"]!).Select(set => set!["id"]!.GetValue<int>()).ToArray();
        visibleIds.ShouldContain(project.VariableSetId);
        visibleIds.ShouldNotContain(variableSetId);

        var detail = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/variable-sets/{variableSetId}");
        detail.Status.ShouldBe(HttpStatusCode.NotFound, detail.Raw);
        var delete = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Delete, $"/api/v2/variable-sets/{variableSetId}");
        delete.Status.ShouldBe(HttpStatusCode.NotFound, delete.Raw);

        var reserved = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/variable-sets",
            new { name = "Reserved owner type", ownerType = VariableSetOwnerType.Runbook });
        reserved.Status.ShouldBe(HttpStatusCode.BadRequest, reserved.Raw);
    }
}
