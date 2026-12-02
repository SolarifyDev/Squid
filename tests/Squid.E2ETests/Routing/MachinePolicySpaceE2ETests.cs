using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Machines;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space
/// membership, authorization and validation, the global exception filter, the data seeders) on a TestServer over a real, isolated Postgres
/// database. Machine policies belong to a space, as in Octopus. A caller acting in space 1 cannot read, edit or delete a policy of another
/// space, whether it owns only space 1 (refused by the resource-scope path) or both spaces (the policy reads as missing in space 1); lists
/// show only the named space's policies; a machine of space 1 cannot be given another space's policy, by an edit (legacy and canonical) or a
/// registration; and a space created through the API gets its own default policy, which its registrations naming no policy then use.
/// </summary>
[Trait("Category", "E2E")]
public class MachinePolicySpaceE2ETests : IClassFixture<ApiHostE2EFixture<MachinePolicySpaceE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;

    public enum Route { Legacy, Canonical }

    public enum Owner { OfSpaceOneOnly, OfBothSpaces }

    private sealed record World(int OtherSpace, RoutingCaller OwnerOfOne, RoutingCaller OwnerOfBoth, int OwnPolicy, int ForeignPolicy, int Machine);

    private static World _world;

    private readonly ApiHostE2EFixture<MachinePolicySpaceE2ETests> _fixture;

    public MachinePolicySpaceE2ETests(ApiHostE2EFixture<MachinePolicySpaceE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<Route, Credential, Owner> AttackCases()
    {
        var cases = new TheoryData<Route, Credential, Owner>();

        foreach (var route in Enum.GetValues<Route>())
        foreach (var credential in Enum.GetValues<Credential>())
        foreach (var owner in Enum.GetValues<Owner>())
            cases.Add(route, credential, owner);

        return cases;
    }

    public static TheoryData<Route, Credential> RouteCases()
    {
        var cases = new TheoryData<Route, Credential>();

        foreach (var route in Enum.GetValues<Route>())
        foreach (var credential in Enum.GetValues<Credential>())
            cases.Add(route, credential);

        return cases;
    }

    // ── A policy of another space, named from space 1 ────────────────────────

    [Theory]
    [MemberData(nameof(AttackCases))]
    public async Task Read_APolicyOfAnotherSpace_IsRefusedAsMissing(Route route, Credential credential, Owner owner)
    {
        var answer = await CallerOf(owner).SendAsync(_fixture.Client, credential, HttpMethod.Get, PolicyPath(route, _world.ForeignPolicy));

        ShouldBeRefusedAsMissing(answer, route, owner);
    }

    [Theory]
    [MemberData(nameof(AttackCases))]
    public async Task Edit_APolicyOfAnotherSpace_IsRefusedAsMissing_AndChangesNothing(Route route, Credential credential, Owner owner)
    {
        var answer = route == Route.Legacy
            ? await CallerOf(owner).SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machine-policies/save", new { machinePolicy = new { id = _world.ForeignPolicy, name = "hijacked", spaceId = SpaceId } })
            : await CallerOf(owner).SendAsync(_fixture.Client, credential, HttpMethod.Put, PolicyPath(route, _world.ForeignPolicy), new { machinePolicy = new { name = "hijacked", spaceId = SpaceId } });

        ShouldBeRefusedAsMissing(answer, route, owner);
        (await StoredPolicyAsync(_world.ForeignPolicy)).ShouldNotBeNull().Name.ShouldNotBe("hijacked");
        (await StoredPolicyAsync(_world.ForeignPolicy)).SpaceId.ShouldBe(_world.OtherSpace);
    }

    [Theory]
    [MemberData(nameof(AttackCases))]
    public async Task Delete_APolicyOfAnotherSpace_IsRefusedAsMissing_AndDeletesNothing(Route route, Credential credential, Owner owner)
    {
        var answer = route == Route.Legacy
            ? await CallerOf(owner).SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machine-policies/delete", new { id = _world.ForeignPolicy })
            : await CallerOf(owner).SendAsync(_fixture.Client, credential, HttpMethod.Delete, PolicyPath(route, _world.ForeignPolicy));

        ShouldBeRefusedAsMissing(answer, route, owner);
        (await StoredPolicyAsync(_world.ForeignPolicy)).ShouldNotBeNull();
    }

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task List_ShowsOnlyTheNamedSpacesPolicies(Route route, Credential credential)
    {
        var inSpaceOne = await ListedIdsAsync(route, credential, SpaceId);
        var inOtherSpace = await ListedIdsAsync(route, credential, _world.OtherSpace);
        var otherDefault = await DefaultPolicyOfAsync(_world.OtherSpace);

        inSpaceOne.ShouldContain(_world.OwnPolicy);
        inSpaceOne.ShouldContain(await DefaultPolicyOfAsync(SpaceId));
        inSpaceOne.ShouldNotContain(_world.ForeignPolicy);
        inSpaceOne.ShouldNotContain(otherDefault);
        inOtherSpace.ShouldBe([_world.ForeignPolicy, otherDefault], ignoreOrder: true);
    }

    // ── A machine of space 1 given another space's policy ────────────────────

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task MachineEdit_WithAPolicyOfAnotherSpace_IsRefused_AndKeepsItsPolicy(Route route, Credential credential)
    {
        var refused = await UpdateMachinePolicyAsync(route, credential, _world.ForeignPolicy);

        refused.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.BadRequest, refused.Raw);
        refused.Code.ShouldBe(400, refused.Raw);
        refused.Body!["msg"]!.GetValue<string>().ShouldBe($"MachinePolicy {_world.ForeignPolicy} not found in space {SpaceId}");
        (await StoredMachinePolicyAsync(_world.Machine)).ShouldNotBe(_world.ForeignPolicy);
    }

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task MachineEdit_WithAPolicyOfItsOwnSpace_StillSucceeds(Route route, Credential credential)
    {
        var accepted = await UpdateMachinePolicyAsync(route, credential, _world.OwnPolicy);

        accepted.Code.ShouldBe(200, accepted.Raw);
        accepted.Data!["machinePolicyId"]!.GetValue<int>().ShouldBe(_world.OwnPolicy);
        (await StoredMachinePolicyAsync(_world.Machine)).ShouldBe(_world.OwnPolicy);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Registration_WithAPolicyOfAnotherSpace_IsRefused_AndRegistersNothing(Credential credential)
    {
        var name = $"policy-space-ssh-{Guid.NewGuid():N}";

        var refused = await RegisterSshAsync(credential, name, _world.ForeignPolicy);

        refused.Status.ShouldBe(HttpStatusCode.OK, refused.Raw);
        refused.Code.ShouldBe(400, refused.Raw);
        refused.Body!["msg"]!.GetValue<string>().ShouldBe($"MachinePolicy {_world.ForeignPolicy} not found in space {SpaceId}");
        (await MachineNamedAsync(name)).ShouldBeNull();
    }

    /// <summary>A registration naming no policy gets its space's default, and one naming an id that matches nothing stores it as given, as before.</summary>
    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Registration_NamingNoPolicy_OrAnUnknownOne_KeepsTodaysBehaviour(Credential credential)
    {
        var noPolicy = $"policy-space-ssh-{Guid.NewGuid():N}";
        var unknownPolicy = $"policy-space-ssh-{Guid.NewGuid():N}";

        (await RegisterSshAsync(credential, noPolicy, null)).Code.ShouldBe(200);
        (await RegisterSshAsync(credential, unknownPolicy, Missing)).Code.ShouldBe(200);

        (await MachineNamedAsync(noPolicy)).MachinePolicyId.ShouldBe(await DefaultPolicyOfAsync(SpaceId));
        (await MachineNamedAsync(unknownPolicy)).MachinePolicyId.ShouldBe(Missing);
    }

    // ── A space created through the API ──────────────────────────────────────

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task CreatingASpace_GivesItExactlyOneDefaultPolicy_ThatItsRegistrationsUse(Credential credential)
    {
        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        var caller = new RoutingCaller(administrator.Jwt, administrator.ApiKey);
        var slug = $"policy-space-{Guid.NewGuid():N}"[..24];

        var created = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/v2/spaces", new { name = slug, slug }, spaceId: null);
        var spaceId = created.Data!["id"]!.GetValue<int>();
        var name = $"policy-space-ssh-{Guid.NewGuid():N}";

        var registered = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machines/register/ssh", new { machineName = name, spaceId, host = "10.0.0.2" }, spaceId: null);

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        registered.Code.ShouldBe(200, registered.Raw);
        (await DefaultPoliciesOfAsync(spaceId)).ShouldHaveSingleItem().Name.ShouldBe(DefaultMachinePolicyProvisioner.DefaultPolicyName);
        (await MachineNamedAsync(name)).MachinePolicyId.ShouldBe(await DefaultPolicyOfAsync(spaceId));
    }

    // ── Assertions ───────────────────────────────────────────────────────────

    // An owner of space 1 only is refused by the resource-scope path; an owner of both spaces reads the policy as missing in space 1, with
    // exactly the answer an id that matches nothing gets.
    private static void ShouldBeRefusedAsMissing(RoutingAnswer answer, Route route, Owner owner)
    {
        answer.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldNotBe(200, answer.Raw);

        if (owner == Owner.OfBothSpaces) answer.Body!["msg"]!.GetValue<string>().ShouldBe($"MachinePolicy {_world.ForeignPolicy} not found");
        if (owner == Owner.OfBothSpaces && route == Route.Legacy) answer.Code.ShouldBe(500, "a missing policy answers code 500 on the legacy routes, as it always has");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private RoutingCaller CallerOf(Owner owner) => owner == Owner.OfBothSpaces ? _world.OwnerOfBoth : _world.OwnerOfOne;

    private static string PolicyPath(Route route, int id) => route == Route.Legacy ? $"/api/machine-policies/{id}" : $"/api/v2/machine-policies/{id}";

    private async Task<List<int>> ListedIdsAsync(Route route, Credential credential, int spaceId)
    {
        var path = route == Route.Legacy ? "/api/machine-policies/list" : "/api/v2/machine-policies?take=500";
        var answer = await _world.OwnerOfBoth.SendAsync(_fixture.Client, credential, HttpMethod.Get, path, spaceId: spaceId);
        var items = route == Route.Legacy ? answer.Data!["machinePolicies"]! : answer.Data!["items"]!;

        answer.Code.ShouldBe(200, answer.Raw);

        return items.AsArray().Select(p => p!["id"]!.GetValue<int>()).ToList();
    }

    private Task<RoutingAnswer> UpdateMachinePolicyAsync(Route route, Credential credential, int policyId) => route == Route.Legacy
        ? _world.OwnerOfBoth.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machines/update", new { machineId = _world.Machine, machinePolicyId = policyId })
        : _world.OwnerOfBoth.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"/api/v2/machines/{_world.Machine}", new { machinePolicyId = policyId });

    private Task<RoutingAnswer> RegisterSshAsync(Credential credential, string name, int? policyId) => _world.OwnerOfBoth.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/machines/register/ssh", new { machineName = name, spaceId = SpaceId, host = "10.0.0.1", machinePolicyId = policyId });

    // ── Stored state ─────────────────────────────────────────────────────────

    private Task<MachinePolicy> StoredPolicyAsync(int id) => _fixture.Run<SquidDbContext, MachinePolicy>(db => db.Set<MachinePolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id));

    private Task<List<MachinePolicy>> DefaultPoliciesOfAsync(int spaceId) => _fixture.Run<SquidDbContext, List<MachinePolicy>>(db => db.Set<MachinePolicy>().AsNoTracking().Where(p => p.SpaceId == spaceId && p.IsDefault).ToListAsync());

    private async Task<int> DefaultPolicyOfAsync(int spaceId) => (await DefaultPoliciesOfAsync(spaceId)).Single().Id;

    private Task<int?> StoredMachinePolicyAsync(int machineId) => _fixture.Run<SquidDbContext, int?>(async db => (await db.Set<Machine>().AsNoTracking().SingleAsync(m => m.Id == machineId)).MachinePolicyId);

    private Task<Machine> MachineNamedAsync(string name) => _fixture.Run<SquidDbContext, Machine>(db => db.Set<Machine>().AsNoTracking().SingleOrDefaultAsync(m => m.Name == name));

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);

        await _fixture.Run<IDefaultMachinePolicyProvisioner>(provisioner => provisioner.EnsureAsync(otherSpace, CancellationToken.None));

        var ownerOfOne = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId);
        var ownerOfBoth = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId, otherSpace);

        return new World(otherSpace, ownerOfOne, ownerOfBoth, await AddPolicyAsync(SpaceId), await AddPolicyAsync(otherSpace), await AddMachineAsync(SpaceId));
    }

    private async Task<int> AddPolicyAsync(int spaceId)
    {
        var policy = new MachinePolicy { Name = $"policy-space-{Guid.NewGuid():N}", SpaceId = spaceId };

        await _fixture.Run<IMachinePolicyDataProvider>(provider => provider.AddAsync(policy));

        return policy.Id;
    }

    private async Task<int> AddMachineAsync(int spaceId)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var machine = new Machine { Name = $"policy-space-machine-{suffix}", Slug = $"policy-space-machine-{suffix}", Roles = "[]", EnvironmentIds = "[]", SpaceId = spaceId, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{suffix}}","Thumbprint":"THUMB-{{suffix}}"}""" };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine.Id;
    }
}
