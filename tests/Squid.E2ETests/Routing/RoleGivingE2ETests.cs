using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database, signed-in people, both the first and the v2 addresses. Who owns one project of a space manages its
/// teams, and gives through them no more than that project; a space owner and an administrator give what they gave before.
/// </summary>
[Trait("Category", "E2E")]
public class RoleGivingE2ETests(ApiHostE2EFixture<RoleGivingE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<RoleGivingE2ETests>>
{
    private readonly DeliveryApi _api = new(fixture.Client);

    [Fact]
    public async Task Roles_AreGivenOnlyByWhoHoldsThem()
    {
        var world = await DeliverySeed.CreateAsync(fixture, $"giving-{Guid.NewGuid():N}"[..20]);
        var ofOneProject = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1, world.ProjectId);
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var administrator = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SystemAdministrator, null);
        var newcomer = (await fixture.CreateUserAsync($"newcomer-{Guid.NewGuid():N}", "Newcomer-e2e-1!")).UserAccount.Id;
        var team = await CreateTeamAsync(administrator);
        var viewerRole = await RoleIdAsync(BuiltInRoles.ProjectViewer);
        var viewer = new { userRoleId = viewerRole, spaceId = 1 };

        foreach (var assign in new[] { $"/api/teams/{team}/roles/assign", $"/api/v2/teams/{team}/role-assignments" })
            (await _api.PostAsync(ofOneProject, assign, viewer)).ShouldBeRefused();

        (await _api.PostAsync(ofOneProject, $"/api/v2/teams/{team}/role-assignments", viewer)).Status.ShouldBe(HttpStatusCode.Forbidden);

        foreach (var assign in new[] { $"/api/teams/{await CreateTeamAsync(administrator)}/roles/assign", $"/api/v2/teams/{await CreateTeamAsync(administrator)}/role-assignments" })
        {
            var given = await _api.PostAsync(ofOneProject, assign, new { userRoleId = viewerRole, spaceId = 1, projectIds = new[] { world.ProjectId } });

            given.ShouldBeDone("limited to the caller's own project from the start");
            given.Data["projectIds"].AsArray().Select(id => id.GetValue<int>()).ShouldBe([world.ProjectId]);
        }

        (await _api.PostAsync(ofOneProject, $"/api/teams/{team}/members/add", new { userId = newcomer })).ShouldBeDone("the team holds no role yet");
        (await _api.PostAsync(owner, $"/api/teams/{team}/members/remove", new { userId = newcomer })).ShouldBeDone();
        (await _api.PostAsync(owner, $"/api/teams/{team}/roles/assign", viewer)).ShouldBeDone();

        foreach (var add in new[] { $"/api/teams/{team}/members/add", $"/api/v2/teams/{team}/members" })
            (await _api.PostAsync(ofOneProject, add, new { userId = newcomer })).ShouldBeRefused();

        var assignment = await AssignmentAsync(team);
        var scope = $"/api/teams/{team}/roles/{assignment}/scope";
        (await _api.PostAsync(ofOneProject, scope, Scope(world.ProjectId))).ShouldBeDone("narrowing takes away");
        (await _api.PostAsync(ofOneProject, scope, Scope())).ShouldBeRefused();
        (await _api.PostAsync(ofOneProject, $"/api/teams/{team}/members/add", new { userId = newcomer })).ShouldBeDone("the team now holds no more than the caller");

        (await _api.PostAsync(owner, scope, Scope())).ShouldBeDone();
        (await _api.PostAsync(owner, $"/api/teams/{team}/roles/assign", new { userRoleId = await RoleIdAsync(BuiltInRoles.SpaceOwner), spaceId = 1 })).ShouldBeDone();
        (await _api.PostAsync(administrator, $"/api/teams/{await AdministratorsAsync()}/members/add", new { userId = newcomer })).ShouldBeDone();
    }

    private static object Scope(params int[] projectIds) => new { projectIds, environmentIds = Array.Empty<int>(), projectGroupIds = Array.Empty<int>() };

    private async Task<int> CreateTeamAsync(DeliveryCaller caller)
    {
        var created = await _api.PostAsync(caller, "/api/teams/create", new { name = $"team-{Guid.NewGuid():N}", spaceId = 1 });

        return created.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"Creating a team failed: {created.Raw}");
    }

    private Task<int> RoleIdAsync(BuiltInRoleDefinition role) => fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<UserRole>(r => r.Name == role.Name).Select(r => r.Id).SingleAsync());

    private Task<int> AssignmentAsync(int teamId) => fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<ScopedUserRole>(r => r.TeamId == teamId).Select(r => r.Id).SingleAsync());

    // The team this test's administrator holds the role through.
    private Task<int> AdministratorsAsync() => fixture.Run<IRepository, int>(async repository =>
    {
        var roleId = await RoleIdAsync(BuiltInRoles.SystemAdministrator);

        return await repository.QueryNoTracking<ScopedUserRole>(r => r.UserRoleId == roleId && r.SpaceId == null).Select(r => r.TeamId.Value).FirstAsync();
    });
}

// By the code in the body: the first addresses carry the outcome only there, the v2 ones as the status too.
internal static class RoleGivingAnswers
{
    public static void ShouldBeDone(this DeliveryResponse answer, string because = null) => answer.Code.ShouldBe(200, because ?? answer.Raw);

    public static void ShouldBeRefused(this DeliveryResponse answer)
    {
        answer.Code.ShouldBe(403, answer.Raw);
        answer.Raw.ShouldContain("Nobody can give more than they hold themselves");
    }
}
