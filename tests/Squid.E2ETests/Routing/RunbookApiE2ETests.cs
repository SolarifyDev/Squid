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

    [Fact]
    public async Task CanonicalRoutes_UseRouteIdentityAndPreserveLegacyListEnvelope()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);
        var project = await PinnedProject.CreateAsync(fixture, owner.Jwt, $"runbook-v2-{Guid.NewGuid():N}");
        var projectId = project.ProjectId;
        const string path = "/api/v2/runbooks";

        var created = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, path,
            new { runbook = new { projectId, name = "Canonical Runbook" } });
        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);
        var id = created.Data!["id"]!.GetValue<int>();

        var updated = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Put, $"{path}/{id}",
            new { id = int.MaxValue, projectId, runbook = new { name = "Updated Runbook" } });
        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(id);
        updated.Data!["name"]!.GetValue<string>().ShouldBe("Updated Runbook");

        var copied = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Post, $"{path}/{id}/copies",
            new { sourceRunbookId = int.MaxValue, projectId, name = "Copied Runbook" });
        copied.Status.ShouldBe(HttpStatusCode.OK, copied.Raw);
        var copyId = copied.Data!["id"]!.GetValue<int>();
        copyId.ShouldNotBe(id);

        var list = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"{path}?projectId={projectId}&pageSize=1");
        list.Status.ShouldBe(HttpStatusCode.OK, list.Raw);
        list.Data!["totalCount"]!.GetValue<int>().ShouldBe(2);
        ((JsonArray)list.Data!["items"]!).ShouldHaveSingleItem();

        var legacy = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/runbooks/list?projectId={projectId}");
        legacy.Status.ShouldBe(HttpStatusCode.OK, legacy.Raw);
        legacy.Header("Link").ShouldContain(path);
        legacy.Data!["count"]!.GetValue<int>().ShouldBe(2);
        ((JsonArray)legacy.Data!["runbooks"]!).Count.ShouldBe(2);

        var deleted = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Delete,
            $"{path}/{copyId}?projectId={projectId}&id={id}");
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        deleted.Data!["id"]!.GetValue<int>().ShouldBe(copyId);

        var missing = await owner.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"{path}/{copyId}?projectId={projectId}");
        missing.Status.ShouldBe(HttpStatusCode.NotFound, missing.Raw);
    }
}
