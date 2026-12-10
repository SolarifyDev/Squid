using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: <c>POST api/v2/plans</c> over HTTP through the production API host (API-key and JWT authentication, the real operation binder,
/// the whole Mediator pipe ending in the dry-run step, the real previewers) on a TestServer over a real, isolated Postgres database. A plan sent
/// to a second space creates a project whose body names no space and whose project group and lifecycle belong to space 1, as an AI agent did in
/// the field: the plan's space is the project's space, so a ReadOnly second space blocks the agent's preview, and the references to space 1 are
/// a <c>ReferencesOutsideSpace</c> blocker for anyone, at preview, with no token to apply and no project written. The caller is a system
/// administrator (its JWT, and an AI-agent key it created), who may act in any space, so the pipeline's authorization lets every preview through.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class CrossSpacePlanE2ETests : IClassFixture<ApiHostE2EFixture<CrossSpacePlanE2ETests>>, IAsyncLifetime
{
    private const string Plans = "/api/v2/plans";
    private const string Policy = "/api/v2/spaces/agent-policy";

    private readonly ApiHostE2EFixture<CrossSpacePlanE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _agent;
    private DeliveryCaller _administrator;
    private int _otherSpaceId;
    private int _groupId;
    private int _lifecycleId;

    public CrossSpacePlanE2ETests(ApiHostE2EFixture<CrossSpacePlanE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var name = $"xspace-{Guid.NewGuid():N}"[..20];

        _otherSpaceId = await SpaceIsolation.CreateSpaceAsync(_fixture);
        _administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        _owner = new RoutingCaller(_administrator.Jwt, null);
        _agent = _owner with { ApiKey = await CreateAgentKeyAsync() };

        await DeliverySeed.CreateAsync(_fixture, name);

        _groupId = int.Parse(await ScalarAsync($"SELECT id::text FROM project_group WHERE name = '{name}-group'"));
        _lifecycleId = int.Parse(await ScalarAsync($"SELECT id::text FROM lifecycle WHERE name = '{name}-lifecycle'"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AnAgentsPlanInAReadOnlySpace_IsBlocked_EvenWhenItsReferencesAreInAnEnabledSpace()
    {
        var name = $"ro-{Guid.NewGuid():N}";
        await SetPolicyAsync(_otherSpaceId, 2);

        var preview = await PreviewAsync(Credential.ApiKey, name);

        preview.Status.ShouldBe(HttpStatusCode.OK, preview.Raw);
        Blockers(preview).ShouldContain("AiAgentWritesDisabled", preview.Raw);
        preview.Data!["token"].ShouldBeNull(preview.Raw);
        (await ProjectsNamedAsync(name)).ShouldBe("0");
    }

    [Theory]
    [InlineData(Credential.ApiKey)]
    [InlineData(Credential.Jwt)]
    public async Task APlanNamingAnotherSpacesGroupAndLifecycle_IsBlockedAsReferencesOutsideSpace_AndWritesNothing(Credential credential)
    {
        var name = $"refs-{Guid.NewGuid():N}";
        await SetPolicyAsync(_otherSpaceId, 1);

        var preview = await PreviewAsync(credential, name);

        preview.Status.ShouldBe(HttpStatusCode.OK, preview.Raw);
        Blockers(preview).ShouldBe(["ReferencesOutsideSpace"], preview.Raw);
        preview.Data!["operations"]![0]!["blockers"]![0]!["message"]!.GetValue<string>().ShouldBe($"ProjectGroup {_groupId} not found in space {_otherSpaceId}", "the preview refuses what the save refuses first");
        preview.Data["token"].ShouldBeNull(preview.Raw);
        (await ProjectsNamedAsync(name)).ShouldBe("0");
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    // The plan names the second space in its body only, as the MCP preview tool does; the project's body names none.
    private Task<RoutingAnswer> PreviewAsync(Credential credential, string name)
    {
        var caller = credential == Credential.ApiKey ? _agent : _owner;
        var operation = new { @ref = "create", operationId = "Project_CreateProject", body = new { project = new { name, slug = name, json = "{}", projectGroupId = _groupId, lifecycleId = _lifecycleId } } };

        return caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, Plans, new { spaceId = _otherSpaceId, operations = new object[] { operation } }, spaceId: null);
    }

    private static List<string> Blockers(RoutingAnswer preview) => preview.Data!["operations"]![0]!["blockers"]!.AsArray().Select(b => b!["code"]!.GetValue<string>()).ToList();

    private async Task SetPolicyAsync(int spaceId, int access)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Policy, new { spaceId, agentAccess = access, mediumRiskMode = 1 }, spaceId: null);

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
    }

    private async Task<string> CreateAgentKeyAsync()
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"cross-space plan e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    private Task<string> ProjectsNamedAsync(string name) => ScalarAsync($"SELECT count(*)::text FROM project WHERE name = '{name}'");

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });
}
