using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Interruption;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.Deployments;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Plans;

namespace Squid.IntegrationTests.Services.Plans;

/// <summary>
/// Previews against real Postgres through the real Mediator pipe (space, authorization, unit of work, validation, idempotency, dry run), the
/// real plan service, state stamps, permission checks and canonical reads. Only the binding from operation id to message is a fixture here (the
/// API's binder needs the hosted route table; it is unit-tested and driven over HTTP in the E2E tier). The convergence check: previews of a
/// create, an update, a delete and a deployment leave every row of every table exactly as it was and record no event and no idempotency key.
/// </summary>
public class PlanPreviewIntegrationTests : TestBase
{
    private const int Allowed = 7300;
    private const int Unprivileged = 7301;

    private static readonly RecordingCacheManager Cache = new();

    public PlanPreviewIntegrationTests() : base("PlanPreview", "squid_it_plan_preview", Register)
    {
    }

    private sealed record World(int Environment, int Doomed, int Release, int Interruption);

    public enum Credential { Session, UserKey, AiAgentKey }

    [Fact]
    public async Task PreviewOfACreateUpdateDeleteAndDeployment_WritesNothing_ReservesNoKey_AndIssuesAToken()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), idempotencyKey: "preview-key", "create", "update", "delete", "deploy");

        (await SnapshotAsync()).ShouldBe(before, "a preview must not write a single row (events and idempotency records included)");
        plan.Operations.Select(o => (o.Ref, o.Outcome)).ShouldBe([("create", PlanOperationOutcome.Ready), ("update", PlanOperationOutcome.Ready), ("delete", PlanOperationOutcome.Ready), ("deploy", PlanOperationOutcome.Ready)]);
        plan.Token.ShouldNotBeNullOrEmpty();
        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.RequiresConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task Preview_DescribesEachOperation_WithItsTargetsPermissionsAndDiff()
    {
        var world = await SeedAsync();

        var plan = await PreviewAsync(Allowed, Binder(world), null, "create", "update", "delete", "deploy");
        var (create, update, delete, deploy) = (plan.Operations[0], plan.Operations[1], plan.Operations[2], plan.Operations[3]);

        create.Summary.ShouldBe("Create an environment in the current space.");
        create.Risk.ShouldBe(ChangeRisk.Low);
        create.Diff.ShouldBeNull();
        update.Diff.Changes.Single(c => c.Path == "/name").Requested!.Value.GetString().ShouldBe("Renamed");
        update.Diff.Changes.Select(c => c.Path).ShouldNotContain("/id");
        delete.Diff.Changes.Select(c => c.Path).ShouldContain("/name");
        deploy.Targets.Select(t => (t.Kind, t.Id, t.Found)).ShouldBe([(ResourceKind.Release, world.Release, true), (ResourceKind.Environment, world.Environment, true)]);
        plan.Operations.SelectMany(o => o.Permissions).ShouldAllBe(p => p.Granted);
        deploy.Permissions.Select(p => p.Permission).ShouldBe(["DeploymentCreate"]);
    }

    [Fact]
    public async Task Preview_ByACallerWithoutThePermission_IsBlocked_GetsNoToken_AndWritesNothing()
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(Unprivileged, Binder(world), null, "update");

        (await SnapshotAsync()).ShouldBe(before);
        var update = plan.Operations.ShouldHaveSingleItem();
        update.Outcome.ShouldBe(PlanOperationOutcome.Blocked);
        update.Blockers.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.PermissionDenied);
        update.Permissions.ShouldAllBe(p => !p.Granted);
        update.Diff.UnavailableReason.ShouldBe(PlanDiffDto.ReadDenied);
        plan.Token.ShouldBeNull();
    }

    [Fact]
    public async Task TheToken_BindsTheCallerAndTheState_AndTheStateChangesWithANamedResource()
    {
        var world = await SeedAsync();

        var first = await PreviewAsync(Allowed, Binder(world), null, "update");
        var unchanged = await PreviewAsync(Allowed, Binder(world), null, "update");
        await ExecuteSqlAsync($"UPDATE environment SET last_modified_date = last_modified_date + interval '1 second' WHERE id = {world.Environment}");
        var changed = await PreviewAsync(Allowed, Binder(world), null, "update");

        unchanged.StateFingerprint.ShouldBe(first.StateFingerprint);
        changed.StateFingerprint.ShouldNotBe(first.StateFingerprint);

        var payload = await Run<PlanTokenCodec, PlanTokenPayload>(codec => Task.FromResult(codec.Read(first.Token, DateTimeOffset.UtcNow)));
        payload.UserId.ShouldBe(Allowed);
        payload.SpaceId.ShouldBe(1);
        payload.StateFingerprint.ShouldBe(first.StateFingerprint);
        payload.Risk.ShouldBe(ChangeRisk.Medium);
        DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt).ShouldBe(first.ExpiresAt!.Value);
    }

    [Fact]
    public async Task EveryResourceKind_IsStampedByARealQuery_AndAMissingIdIsAbsent()
    {
        await SeedAsync();

        foreach (var kind in Enum.GetValues<ResourceKind>())
        {
            var stamps = await Run<IResourceStateStamps, IReadOnlyDictionary<int, string>>(s => s.StampAsync(kind, [1, int.MaxValue], CancellationToken.None));

            stamps.Keys.ShouldBe([1, int.MaxValue], ignoreOrder: true, customMessage: kind.ToString());
            stamps[int.MaxValue].ShouldBe(IResourceStateStamps.Absent, kind.ToString());
        }
    }

    [Theory]
    [InlineData(Credential.AiAgentKey, true)]
    [InlineData(Credential.UserKey, false)]
    [InlineData(Credential.Session, false)]
    public async Task PreviewOfAHumanOnlyCommand_IsBlockedForAnAiAgentOnly_AndWritesNothing(Credential credential, bool refused)
    {
        var world = await SeedAsync();
        var before = await SnapshotAsync();

        var plan = await PreviewAsync(credential, Allowed, Binder(world), null, "submit", "protect");

        (await SnapshotAsync()).ShouldBe(before);
        plan.Operations.Select(o => o.Outcome).ShouldAllBe(outcome => outcome == (refused ? PlanOperationOutcome.Blocked : PlanOperationOutcome.Ready));
        plan.Operations.SelectMany(o => o.Blockers).Select(b => b.Code).ShouldBe(refused ? [PlanIssueCodes.HumanOnlyOperation, PlanIssueCodes.HumanOnlyOperation] : []);
        (plan.Token == null).ShouldBe(refused);
    }

    // ── Fixture binder ──────────────────────────────────────────────────────

    private static FixtureBinder Binder(World world) => new(new Dictionary<string, Func<BoundOperation>>
    {
        ["create"] = () => new BoundOperation(new CreateEnvironmentCommand { Name = $"New {Guid.NewGuid():N}", Slug = $"new-{Guid.NewGuid():N}" }, "POST", typeof(CreateEnvironmentResponse), [], []),
        ["update"] = () => new BoundOperation(new UpdateEnvironmentCommand { Id = world.Environment, Name = "Renamed", Slug = "staging" }, "PUT", typeof(UpdateEnvironmentResponse), ["Id"], [], Read(world.Environment)),
        ["delete"] = () => new BoundOperation(new DeleteEnvironmentsCommand { Ids = [world.Doomed] }, "DELETE", typeof(DeleteEnvironmentsResponse), ["Ids"], [], Read(world.Doomed)),
        ["deploy"] = () => new BoundOperation(new CreateDeploymentCommand { ReleaseId = world.Release, EnvironmentId = world.Environment }, "POST", typeof(CreateDeploymentResponse), [], []),
        ["submit"] = () => new BoundOperation(new SubmitInterruptionCommand { InterruptionId = world.Interruption, Values = new() { ["Result"] = "Proceed" } }, "POST", typeof(SubmitInterruptionResponse), ["InterruptionId"], []),
        ["protect"] = () => new BoundOperation(new UpdateEnvironmentProtectionCommand { Id = world.Environment, IsProtected = false }, "PUT", typeof(UpdateEnvironmentProtectionResponse), ["Id"], [])
    });

    private static BoundOperation Read(int environmentId) => new(new GetEnvironmentRequest { Id = environmentId }, "GET", typeof(GetEnvironmentResponse), ["Id"], []);

    private sealed class FixtureBinder(Dictionary<string, Func<BoundOperation>> operations) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation) => operations[operation.OperationId]();
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    private Task<PlanDto> PreviewAsync(int userId, FixtureBinder binder, string idempotencyKey, params string[] operations) => PreviewAsync(Credential.Session, userId, binder, idempotencyKey, operations);

    private async Task<PlanDto> PreviewAsync(Credential credential, int userId, FixtureBinder binder, string idempotencyKey, params string[] operations)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(credential, userId)) };

        if (idempotencyKey != null) http.Request.Headers["Idempotency-Key"] = idempotencyKey;

        accessor.HttpContext = http;

        try
        {
            var request = new CreatePlanRequest { SpaceId = 1, Operations = operations.Select(o => new PlanOperationDto { Ref = o, OperationId = o }).ToList() };
            var response = await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request), builder => AsCaller(builder, userId, binder));

            return response.Data;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static ClaimsIdentity Identity(Credential credential, int userId) => credential == Credential.Session
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Bearer")
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "801"), new Claim(SquidClaimTypes.ApiKeyKind, (credential == Credential.AiAgentKey ? ApiKeyKind.AiAgent : ApiKeyKind.User).ToString())], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private static void AsCaller(ContainerBuilder builder, int userId, FixtureBinder binder)
    {
        builder.RegisterInstance<ICurrentUser>(new Caller(userId)).SingleInstance();
        builder.RegisterInstance<IOperationBinder>(binder).SingleInstance();
    }

    private sealed class Caller(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"plan-caller-{id}";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-plan-preview-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    // ── World ───────────────────────────────────────────────────────────────

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var lifecycle = await builder.CreateLifecycleAsync($"Lifecycle {suffix}");
            var group = await builder.CreateProjectGroupAsync($"Group {suffix}");
            var environment = await builder.CreateEnvironmentAsync($"Staging {suffix}");
            var doomed = await builder.CreateEnvironmentAsync($"Doomed {suffix}");
            var project = await builder.CreateProjectAsync(0, 0, group.Id, lifecycle.Id, $"Project {suffix}");
            var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");
            var task = await builder.CreateServerTaskAsync();
            var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, release.Id, task.Id, channel.Id);
            var interruption = new DeploymentInterruption { ServerTaskId = task.Id, DeploymentId = deployment.Id, InterruptionType = InterruptionType.ManualIntervention, StepName = "Approve", ActionName = "Approve", SpaceId = 1 };

            db.Set<DeploymentInterruption>().Add(interruption);
            await db.SaveChangesAsync();

            world = new World(environment.Id, doomed.Id, release.Id, interruption.Id);
        });

        await GrantAsync();

        return world;
    }

    private async Task GrantAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM team_member WHERE user_id = {Allowed}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "Everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "plan-preview-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = Allowed });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    // ── Database snapshot ───────────────────────────────────────────────────

    /// <summary>
    /// Every row of every table, as text: a preview that wrote anything anywhere changes it. The one table left out is <c>server_replica</c>, which
    /// the replica heartbeat (a background timer of the container, not of any request) writes on its own schedule.
    /// </summary>
    private async Task<Dictionary<string, string>> SnapshotAsync()
    {
        var tables = await QueryAsync("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name <> 'server_replica' ORDER BY table_name");
        var sql = string.Join(" UNION ALL ", tables.Select(t => $"SELECT '{t}', count(*)::text || ':' || md5(coalesce(string_agg(x::text, '|' ORDER BY x::text), '')) FROM \"{t}\" x"));
        var rows = await QueryPairsAsync(sql);

        return rows;
    }

    private Task<List<string>> QueryAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<string>();

        while (await reader.ReadAsync()) values.Add(reader.GetString(0));

        return values;
    });

    private Task<Dictionary<string, string>> QueryPairsAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new Dictionary<string, string>();

        while (await reader.ReadAsync()) values[reader.GetString(0)] = reader.GetString(1);

        return values;
    });

    private Task<T> ScalarAsync<T>(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T));
    });

    private Task ExecuteSqlAsync(string sql) => WithConnectionAsync(async connection =>
    {
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });

    private Task<T> WithConnectionAsync<T>(Func<NpgsqlConnection, Task<T>> action) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        return await action(connection);
    });
}
