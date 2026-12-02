using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Xunit;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication, MVC conventions and filters, the Mediator pipeline with space
/// membership, authorization and validation, the global exception filter) on a TestServer over a real, isolated Postgres database. A caller
/// who owns space 1 and a second space writes space-1 lifecycles, deployment accounts and certificates over the legacy and the canonical
/// routes. Pointing one at an environment of the other space, or at one that does not exist, is refused (legacy: HTTP 200 with envelope
/// code 400; canonical: HTTP 400) naming only the kind and the ids, and nothing is written. Environments of space 1 keep being accepted, and
/// a record stored before the rule with an environment of another space keeps saving as long as the write adds no new bad reference.
/// </summary>
[Trait("Category", "E2E")]
public class SameSpaceReferencesE2ETests : IClassFixture<ApiHostE2EFixture<SameSpaceReferencesE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const int Missing = 987654;
    private const string Pem = CertificateLegacyResponsesPinnedE2ETests.PinnedCertificatePem;

    public enum Kind { Lifecycle, Account, Certificate }

    public enum Route { Legacy, Canonical }

    private sealed record World(RoutingCaller Caller, int OwnEnvironment, int ForeignEnvironment, int SecondForeignEnvironment);

    private static World _world;

    private readonly ApiHostE2EFixture<SameSpaceReferencesE2ETests> _fixture;

    public SameSpaceReferencesE2ETests(ApiHostE2EFixture<SameSpaceReferencesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public static TheoryData<Kind, Route, Credential> Cases()
    {
        var cases = new TheoryData<Kind, Route, Credential>();

        foreach (var kind in Enum.GetValues<Kind>())
        foreach (var route in Enum.GetValues<Route>())
        foreach (var credential in Enum.GetValues<Credential>())
            cases.Add(kind, route, credential);

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Create_ReferencingAnEnvironmentOfAnotherSpace_IsRefused_AndWritesNothing(Kind kind, Route route, Credential credential)
    {
        var name = UniqueName(kind);

        var answer = await SendCreateAsync(kind, route, credential, name, [_world.OwnEnvironment, _world.ForeignEnvironment]);

        ShouldBeRefused(answer, route, [_world.ForeignEnvironment]);
        (await CountByNameAsync(kind, name)).ShouldBe(0, "a refused create must not leave a record behind");
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Create_ReferencingAMissingEnvironment_IsRefusedTheSameWay(Kind kind, Route route, Credential credential)
    {
        var answer = await SendCreateAsync(kind, route, credential, UniqueName(kind), [Missing]);

        ShouldBeRefused(answer, route, [Missing]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Update_AddingAnEnvironmentOfAnotherSpace_IsRefused_AndKeepsTheStoredEnvironments(Kind kind, Route route, Credential credential)
    {
        var id = await SeedAsync(kind, [_world.OwnEnvironment]);

        var answer = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment]);

        ShouldBeRefused(answer, route, [_world.ForeignEnvironment]);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CreateAndUpdate_WithEnvironmentsOfTheOwnSpace_StillSucceed(Kind kind, Route route, Credential credential)
    {
        var created = await SendCreateAsync(kind, route, credential, UniqueName(kind), [_world.OwnEnvironment]);
        var id = CreatedId(kind, created);

        var updated = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment]);

        created.Code.ShouldBe(route == Route.Legacy ? 200 : 201, created.Raw);
        updated.Code.ShouldBe(200, updated.Raw);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task StoredRecordAlreadyReferencingAnotherSpace_KeepsSaving_ButCannotAddAnotherBadReference(Kind kind, Route route, Credential credential)
    {
        var id = await SeedAsync(kind, [_world.OwnEnvironment, _world.ForeignEnvironment]);

        var kept = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment]);
        var added = await SendUpdateAsync(kind, route, credential, id, [_world.OwnEnvironment, _world.ForeignEnvironment, _world.SecondForeignEnvironment]);

        kept.Code.ShouldBe(200, kept.Raw);
        ShouldBeRefused(added, route, [_world.SecondForeignEnvironment]);
        (await StoredEnvironmentIdsAsync(kind, id)).ShouldBe([_world.OwnEnvironment, _world.ForeignEnvironment], ignoreOrder: true);
    }

    // ── Assertions ───────────────────────────────────────────────────────────

    private static void ShouldBeRefused(RoutingAnswer answer, Route route, int[] badIds)
    {
        answer.Status.ShouldBe(route == Route.Legacy ? HttpStatusCode.OK : HttpStatusCode.BadRequest, answer.Raw);
        answer.Code.ShouldBe(400, answer.Raw);
        answer.Body!["msg"]!.GetValue<string>().ShouldBe($"Environment {string.Join(", ", badIds)} not found in space {SpaceId}");
    }

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private Task<RoutingAnswer> SendCreateAsync(Kind kind, Route route, Credential credential, string name, int[] environmentIds)
    {
        var path = route == Route.Legacy ? $"/api/{Segment(kind)}/create" : $"/api/v2/{Segment(kind)}";

        return _world.Caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, path, CreateBody(kind, name, environmentIds));
    }

    private Task<RoutingAnswer> SendUpdateAsync(Kind kind, Route route, Credential credential, int id, int[] environmentIds)
    {
        var (method, path) = route == Route.Legacy ? (HttpMethod.Post, $"/api/{Segment(kind)}/update") : (HttpMethod.Put, $"/api/v2/{Segment(kind)}/{id}");

        return _world.Caller.SendAsync(_fixture.Client, credential, method, path, UpdateBody(kind, id, environmentIds));
    }

    private static string Segment(Kind kind) => kind switch
    {
        Kind.Lifecycle => "lifecycles",
        Kind.Account => "deployment-accounts",
        _ => "certificates"
    };

    private static object CreateBody(Kind kind, string name, int[] environmentIds) => kind switch
    {
        Kind.Lifecycle => new { lifecyclePhase = LifecycleModel(name, environmentIds) },
        Kind.Account => new { spaceId = SpaceId, name, accountType = 1, credentials = new { username = "user", password = "secret" }, environmentIds },
        _ => new { spaceId = SpaceId, name, notes = "e2e", certificateData = Pem, environmentIds }
    };

    private static object UpdateBody(Kind kind, int id, int[] environmentIds) => kind switch
    {
        Kind.Lifecycle => new { id, lifecyclePhase = LifecycleModel(UniqueName(kind), environmentIds) },
        Kind.Account => new { id, spaceId = SpaceId, name = UniqueName(kind), environmentIds },
        _ => new { id, spaceId = SpaceId, name = UniqueName(kind), notes = "renamed", environmentIds }
    };

    // The environments are split across a phase's automatic and optional targets so both lists are written through the check.
    private static object LifecycleModel(string name, int[] environmentIds) => new
    {
        lifecycle = new { name, slug = name, spaceId = SpaceId },
        phases = new[] { new { name = "only", sortOrder = 1, automaticDeploymentTargetIds = environmentIds.Take(1).ToArray(), optionalDeploymentTargetIds = environmentIds.Skip(1).ToArray() } }
    };

    private static int CreatedId(Kind kind, RoutingAnswer answer) => kind switch
    {
        Kind.Lifecycle => answer.Data!["lifecyclePhase"]!["lifecycle"]!["id"]!.GetValue<int>(),
        Kind.Account => answer.Data!["deploymentAccount"]!["id"]!.GetValue<int>(),
        _ => answer.Data!["certificate"]!["id"]!.GetValue<int>()
    };

    private static string UniqueName(Kind kind) => $"same-space-{kind}-{Guid.NewGuid():N}".ToLowerInvariant();

    // ── Stored state ─────────────────────────────────────────────────────────

    private Task<int> SeedAsync(Kind kind, int[] environmentIds) => kind switch
    {
        Kind.Lifecycle => SeedLifecycleAsync(environmentIds),
        Kind.Account => SeedAccountAsync(environmentIds),
        _ => SeedCertificateAsync(environmentIds)
    };

    private async Task<int> SeedLifecycleAsync(int[] environmentIds)
    {
        var name = UniqueName(Kind.Lifecycle);
        var lifecycle = new Lifecycle { Name = name, Slug = name, SpaceId = SpaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(lifecycle);
            await unitOfWork.SaveChangesAsync();

            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "only", SortOrder = 1 };

            await repository.InsertAsync(phase);
            await unitOfWork.SaveChangesAsync();
            await repository.InsertAllAsync(environmentIds.Select(e => new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = e, TargetType = LifecyclePhaseEnvironmentTargetType.Automatic }).ToList());
            await unitOfWork.SaveChangesAsync();
        });

        return lifecycle.Id;
    }

    private async Task<int> SeedAccountAsync(int[] environmentIds)
    {
        var name = UniqueName(Kind.Account);
        var account = new DeploymentAccount { Name = name, Slug = name, SpaceId = SpaceId, AccountType = AccountType.UsernamePassword, Credentials = """{"Username":"u","Password":"p"}""", EnvironmentIds = JsonSerializer.Serialize(environmentIds) };

        await _fixture.Run<IDeploymentAccountDataProvider>(provider => provider.AddAccountAsync(account));

        return account.Id;
    }

    private async Task<int> SeedCertificateAsync(int[] environmentIds)
    {
        var certificate = new Certificate { Name = UniqueName(Kind.Certificate), SpaceId = SpaceId, Thumbprint = Guid.NewGuid().ToString("N"), CertificateData = "data", Password = "secret", EnvironmentIds = JsonSerializer.Serialize(environmentIds) };

        await _fixture.Run<ICertificateDataProvider>(provider => provider.AddCertificateAsync(certificate));

        return certificate.Id;
    }

    private Task<int[]> StoredEnvironmentIdsAsync(Kind kind, int id) => _fixture.Run<SquidDbContext, int[]>(async db => kind switch
    {
        Kind.Lifecycle => await db.Set<LifecyclePhaseEnvironment>().AsNoTracking().Where(e => db.Set<LifecyclePhase>().Any(p => p.Id == e.PhaseId && p.LifecycleId == id)).Select(e => e.EnvironmentId).ToArrayAsync(),
        Kind.Account => Ids(await db.Set<DeploymentAccount>().AsNoTracking().Where(a => a.Id == id).Select(a => a.EnvironmentIds).SingleAsync()),
        _ => Ids(await db.Set<Certificate>().AsNoTracking().Where(c => c.Id == id).Select(c => c.EnvironmentIds).SingleAsync())
    });

    private static int[] Ids(string json) => string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<int[]>(json);

    private Task<int> CountByNameAsync(Kind kind, string name) => _fixture.Run<SquidDbContext, int>(db => kind switch
    {
        Kind.Lifecycle => db.Set<Lifecycle>().CountAsync(l => l.Name == name),
        Kind.Account => db.Set<DeploymentAccount>().CountAsync(a => a.Name == name),
        _ => db.Set<Certificate>().CountAsync(c => c.Name == name)
    });

    // ── World ────────────────────────────────────────────────────────────────

    private async Task<World> SeedWorldAsync()
    {
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], SpaceId, otherSpace);

        return new World(caller, await AddEnvironmentAsync(SpaceId), await AddEnvironmentAsync(otherSpace), await AddEnvironmentAsync(otherSpace));
    }

    private async Task<int> AddEnvironmentAsync(int spaceId)
    {
        var slug = $"same-space-{Guid.NewGuid():N}";
        var environment = new Environment { Name = slug, Slug = slug, SpaceId = spaceId, SortOrder = 0 };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment.Id;
    }
}
