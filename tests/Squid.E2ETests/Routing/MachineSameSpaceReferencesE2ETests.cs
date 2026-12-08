using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space
/// membership, authorization and validation, the global exception filter) on a TestServer over a real, isolated Postgres database. A system
/// administrator (whose permissions are not narrowed to one space) edits a space-1 machine over the legacy and the canonical routes, and a
/// caller owning space 1 and a second space registers space-1 targets by ids. Putting the machine in an environment of the other space, or
/// pointing its endpoint at an account of the other space, is refused (legacy: HTTP 200 with envelope code 400; canonical: HTTP 400) naming
/// only the kind and the ids, and nothing is written. An edit adding an id that matches nothing is refused the same way; a registration
/// stores it as it always did. Own-space edits keep succeeding, and a machine stored with an environment of another space keeps saving while
/// the edit adds no new bad reference.
/// </summary>
[Trait("Category", "E2E")]
public class MachineSameSpaceReferencesE2ETests : IClassFixture<ApiHostE2EFixture<MachineSameSpaceReferencesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;

    public enum Route { Legacy, Canonical }

    public enum Target { Ssh, OpenClaw, KubernetesApi }

    private sealed record World(RoutingCaller Administrator, RoutingCaller TwoSpaceOwner, int OwnEnvironment, int ForeignEnvironment, int SecondForeignEnvironment, int OwnAccount, int ForeignAccount);

    private static World _world;

    private readonly ApiHostE2EFixture<MachineSameSpaceReferencesE2ETests> _fixture;

    public MachineSameSpaceReferencesE2ETests(ApiHostE2EFixture<MachineSameSpaceReferencesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<Route, Credential> Routes()
    {
        var cases = new TheoryData<Route, Credential>();

        foreach (var route in Enum.GetValues<Route>())
        foreach (var credential in Enum.GetValues<Credential>())
            cases.Add(route, credential);

        return cases;
    }

    public static TheoryData<Target, Credential> Targets()
    {
        var cases = new TheoryData<Target, Credential>();

        foreach (var target in Enum.GetValues<Target>())
        foreach (var credential in Enum.GetValues<Credential>())
            cases.Add(target, credential);

        return cases;
    }

    // ── Edit ─────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Edit_PuttingTheMachineInAnEnvironmentOfAnotherSpace_IsRefused_AndKeepsItsEnvironments(Route route, Credential credential)
    {
        var id = await SeedSshMachineAsync([_world.OwnEnvironment]);

        var answer = await SendEditAsync(route, credential, id, new { environmentIds = new[] { _world.OwnEnvironment, _world.ForeignEnvironment } });

        ShouldBeRefused(answer, route, $"Environment {_world.ForeignEnvironment} not found in space {SpaceId}");
        (await StoredAsync(id)).EnvironmentIds.ShouldBe([_world.OwnEnvironment]);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Edit_PointingTheEndpointAtAnAccountOfAnotherSpace_IsRefused_AndKeepsItsAccount(Route route, Credential credential)
    {
        var id = await SeedSshMachineAsync([_world.OwnEnvironment], _world.OwnAccount);

        var answer = await SendEditAsync(route, credential, id, new { resourceReferences = new[] { AccountRef(_world.ForeignAccount) } });

        ShouldBeRefused(answer, route, $"DeploymentAccount {_world.ForeignAccount} not found in space {SpaceId}");
        (await StoredAsync(id)).AccountIds.ShouldBe([_world.OwnAccount]);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Edit_AddingAnEnvironmentThatDoesNotExist_IsRefusedTheSameWay(Route route, Credential credential)
    {
        var id = await SeedSshMachineAsync([]);

        var answer = await SendEditAsync(route, credential, id, new { environmentIds = new[] { Missing } });

        ShouldBeRefused(answer, route, $"Environment {Missing} not found in space {SpaceId}");
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Edit_WithReferencesOfTheOwnSpace_StillSucceeds(Route route, Credential credential)
    {
        var id = await SeedSshMachineAsync([]);

        var answer = await SendEditAsync(route, credential, id, new { environmentIds = new[] { _world.OwnEnvironment }, resourceReferences = new[] { AccountRef(_world.OwnAccount) } });

        var stored = await StoredAsync(id);

        answer.Code.ShouldBe(200, answer.Raw);
        stored.EnvironmentIds.ShouldBe([_world.OwnEnvironment]);
        stored.AccountIds.ShouldBe([_world.OwnAccount]);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task StoredMachineAlreadyInAnotherSpacesEnvironment_KeepsSaving_ButCannotAddAnother(Route route, Credential credential)
    {
        var id = await SeedSshMachineAsync([_world.OwnEnvironment, _world.ForeignEnvironment]);

        var renamed = await SendEditAsync(route, credential, id, new { name = $"renamed-{Guid.NewGuid():N}", isDisabled = true });
        var kept = await SendEditAsync(route, credential, id, new { environmentIds = new[] { _world.OwnEnvironment, _world.ForeignEnvironment } });
        var added = await SendEditAsync(route, credential, id, new { environmentIds = new[] { _world.OwnEnvironment, _world.ForeignEnvironment, _world.SecondForeignEnvironment } });

        renamed.Code.ShouldBe(200, renamed.Raw);
        kept.Code.ShouldBe(200, kept.Raw);
        ShouldBeRefused(added, route, $"Environment {_world.SecondForeignEnvironment} not found in space {SpaceId}");
        (await StoredAsync(id)).EnvironmentIds.ShouldBe([_world.OwnEnvironment, _world.ForeignEnvironment]);
    }

    // ── Registration by ids ──────────────────────────────────────────────────

    // Naming only the other space's environment (and one that matches nothing) passes authorization, which sees a single resource space the
    // caller also owns; mixing in an own-space environment is already refused there as resources of several spaces.
    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Register_InAnEnvironmentOfAnotherSpace_IsRefused_AndWritesNothing(Target target, Credential credential)
    {
        var name = UniqueName(target);

        var answer = await SendRegisterAsync(_world.TwoSpaceOwner, credential, target, name, [_world.ForeignEnvironment, Missing]);

        ShouldBeRefused(answer, Route.Legacy, $"Environment {_world.ForeignEnvironment} not found in space {SpaceId}");
        (await CountByNameAsync(name)).ShouldBe(0, "a refused registration must not leave a machine behind");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task RegisterSsh_WithAnAccountOfAnotherSpace_IsRefused_ForASystemAdministratorToo(Credential credential)
    {
        var name = UniqueName(Target.Ssh);
        var body = new { spaceId = SpaceId, machineName = name, host = "ssh.example", environmentIds = new[] { _world.OwnEnvironment }, resourceReferences = new[] { AccountRef(_world.ForeignAccount) } };

        var answer = await _world.Administrator.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machines/register/ssh", body);

        ShouldBeRefused(answer, Route.Legacy, $"DeploymentAccount {_world.ForeignAccount} not found in space {SpaceId}");
        (await CountByNameAsync(name)).ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task Register_InOwnAndMissingEnvironments_StillSucceeds(Target target, Credential credential)
    {
        var name = UniqueName(target);

        var answer = await SendRegisterAsync(_world.TwoSpaceOwner, credential, target, name, [_world.OwnEnvironment, Missing]);

        answer.Code.ShouldBe(200, answer.Raw);
        (await CountByNameAsync(name)).ShouldBe(1);
    }

    // ── Assertions ───────────────────────────────────────────────────────────

    private static void ShouldBeRefused(RoutingAnswer answer, Route route, string message)
    {
        answer.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.BadRequest, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe(message);
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private static object AccountRef(int id) => new { type = (int)EndpointResourceType.AuthenticationAccount, resourceId = id };

    private Task<RoutingAnswer> SendEditAsync(Route route, Credential credential, int id, object fields)
    {
        var body = JsonSerializer.SerializeToNode(fields)!.AsObject();

        if (route == Route.Legacy) body["machineId"] = id;

        var (method, path) = route == Route.Legacy ? (HttpMethod.Post, "/api/machines/update") : (HttpMethod.Put, $"/api/v2/machines/{id}");

        return _world.Administrator.SendAsync(_fixture.Client, credential, method, path, body.ToJsonString());
    }

    private Task<RoutingAnswer> SendRegisterAsync(RoutingCaller caller, Credential credential, Target target, string name, int[] environmentIds)
    {
        var (segment, body) = target switch
        {
            Target.Ssh => ("ssh", (object)new { spaceId = SpaceId, machineName = name, host = "ssh.example", environmentIds }),
            Target.OpenClaw => ("openclaw", new { spaceId = SpaceId, machineName = name, baseUrl = "https://claw.example", environmentIds }),
            _ => ("kubernetes-api", new { spaceId = SpaceId, machineName = name, clusterUrl = "https://kube.example:6443", usePodServiceAccount = true, resourceReferences = Array.Empty<object>(), environmentIds })
        };

        return caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, $"/api/machines/register/{segment}", body);
    }

    private static string UniqueName(Target target) => $"same-space-{target}-{Guid.NewGuid():N}"[..36].ToLowerInvariant();

    // ── Stored state ─────────────────────────────────────────────────────────

    private async Task<int> SeedSshMachineAsync(int[] environmentIds, params int[] accountIds)
    {
        var slug = $"same-space-machine-{Guid.NewGuid():N}";
        var endpoint = JsonSerializer.Serialize(new SshEndpointDto { CommunicationStyle = "Ssh", Host = "ssh.example", Port = 22, ResourceReferences = accountIds.Select(a => new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = a }).ToList() });
        var machine = new Machine { Name = slug, Slug = slug, SpaceId = SpaceId, Roles = "[\"web\"]", EnvironmentIds = JsonSerializer.Serialize(environmentIds), Endpoint = endpoint };

        await InsertAsync(machine);

        return machine.Id;
    }

    private async Task<(int[] EnvironmentIds, int[] AccountIds)> StoredAsync(int id)
    {
        var machine = await _fixture.Run<SquidDbContext, Machine>(db => db.Set<Machine>().AsNoTracking().SingleAsync(m => m.Id == id));
        var references = JsonSerializer.Deserialize<SshEndpointDto>(machine.Endpoint).ResourceReferences ?? [];

        return (JsonSerializer.Deserialize<int[]>(machine.EnvironmentIds), references.Select(r => r.ResourceId).ToArray());
    }

    private Task<int> CountByNameAsync(string name) => _fixture.Run<SquidDbContext, int>(db => db.Set<Machine>().CountAsync(m => m.Name == name));

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var administrator = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"same-space-admin-{Guid.NewGuid():N}");
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId, otherSpace);

        return new World(administrator, owner, await AddEnvironmentAsync(SpaceId), await AddEnvironmentAsync(otherSpace), await AddEnvironmentAsync(otherSpace), await AddAccountAsync(SpaceId), await AddAccountAsync(otherSpace));
    }

    private async Task<int> AddEnvironmentAsync(int spaceId)
    {
        var slug = $"same-space-{Guid.NewGuid():N}";
        var environment = new Environment { Name = slug, Slug = slug, SpaceId = spaceId, SortOrder = 0 };

        await InsertAsync(environment);

        return environment.Id;
    }

    private async Task<int> AddAccountAsync(int spaceId)
    {
        var slug = $"same-space-account-{Guid.NewGuid():N}";
        var account = new DeploymentAccount { Name = slug, Slug = slug, SpaceId = spaceId, AccountType = AccountType.UsernamePassword, Credentials = """{"Username":"u","Password":"p"}""" };

        await InsertAsync(account);

        return account.Id;
    }

    private Task InsertAsync<T>(T entity) where T : class, IEntity => _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();
    });
}
