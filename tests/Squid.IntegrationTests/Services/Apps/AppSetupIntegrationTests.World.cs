using System.IO.Compression;
using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Errors;
using Squid.Core.Services.Events;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.Security;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Apps;
using Squid.Core.Settings.Git;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Constants;
using Squid.Message.Events.Deployments.Deployment;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Requests.Deployments.Deployment;
using Squid.UnitTests.Services.Git;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using SpaceEntity = Squid.Core.Persistence.Entities.Deployments.Space;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The world of these tests, and a server that can be stopped at any point of a run.</summary>
[Collection(GitHttpsServerCollection.Name)]
public partial class AppSetupIntegrationTests : IntegrationTestBase<AppSetupIntegrationTests>, IDisposable
{
    private const string PackageId = "Acme.Shop";
    private const string Role = "web";

    private static readonly Permission[] WhatAPublisherHolds =
    [
        Permission.FeedView, Permission.MachineView, Permission.ProjectCreate, Permission.ProcessEdit, Permission.ReleaseCreate, Permission.ReleaseEdit, Permission.DeploymentCreate, Permission.ProjectView,
        Permission.DeploymentView, Permission.TaskCancel, Permission.TaskView
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-setups-{Guid.NewGuid():N}");
    private readonly GitHttpsServer _gitServer;

    public AppSetupIntegrationTests(GitHttpsServer gitServer) : base("AppSetups", "squid_it_app_setups", RegisterServer)
    {
        _gitServer = gitServer;
        Server.StartAgain();
        Jobs.EnqueuedJobs.Clear();
        Setting.Lease = new AppSetupSetting().Lease;
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private StoppableServer Server => CurrentScope.Resolve<StoppableServer>();

    private AppSetupSetting Setting => CurrentScope.Resolve<AppSetupSetting>();

    private StoppableJobs Jobs => CurrentScope.Resolve<StoppableJobs>();

    // The context's own caller is the real one here (the base has the internal user), so rows carry whoever made them, as in the product.
    private static void RegisterServer(ContainerBuilder builder)
    {
        builder.RegisterType<StoppableServer>().SingleInstance();
        builder.RegisterType<EverythingIsARefusal>().As<IRefusalReader>().SingleInstance();
        builder.RegisterType<StoppableJobs>().AsSelf().As<ISquidBackgroundJobClient>().SingleInstance();
        builder.RegisterDecorator<StoppableStore, IAppSetupStore>();
        builder.RegisterInstance(new GitSourceSetting { TrustedHosts = ["localhost"] });
        builder.RegisterDecorator<RemovableKey, IMasterKeyProvider>();
        RegisterPlans(builder);
        builder.RegisterDecorator<StoppableDeployments, IDeploymentService>();
        builder.RegisterInstance(new AppSetupSetting { RenewEvery = TimeSpan.FromMilliseconds(200) });
        builder.Register(c => new SquidDbContext(c.Resolve<DbContextOptions<SquidDbContext>>(), c.Resolve<ICurrentUser>(), c.Resolve<IAuditDocumentRegistry>(), c.Resolve<IRequestProvenanceAccessor>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
    }

    // ── The world ─────────────────────────────────────────

    private sealed record World(int SpaceId, int EnvironmentId, int MachineId, Person Owner);

    private sealed record Person(int UserId, int? ApiKeyId = null);

    private async Task<World> SetUpAsync()
    {
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = "Disk", Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        var space = await AddAsync(new SpaceEntity { Name = "Space", Slug = $"s{Guid.NewGuid():N}"[..12], Json = "{}" });
        var environment = await AddAsync(new Environment { Name = "Prod", Slug = "prod", SpaceId = space.Id, SortOrder = 0 });
        var machine = await AddAsync(new Machine { Name = "web-1", Slug = "web-1", Roles = DeploymentTargetFinder.SerializeRoles([Role]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environment.Id]), SpaceId = space.Id, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-it","Thumbprint":"IT-THUMBPRINT"}""" });
        var lifecycle = await AddAsync(new Lifecycle { Name = "Default", Slug = "default", SpaceId = space.Id });
        var phase = await AddAsync(new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "Prod", SortOrder = 0 });

        await AddAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
        await AddAsync(new ProjectGroup { Name = "Apps", Slug = "apps", Description = "Apps", SpaceId = space.Id });
        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(space.Id, CancellationToken.None));

        foreach (var version in new[] { "1.0.0", "1.0.1", "1.0.2" }) await PushAsync(space.Id, version);

        return new World(space.Id, environment.Id, machine.Id, await AddPersonAsync(space.Id));
    }

    // It has the same version already, with a file of its own.
    private async Task<int> AddOtherSpaceAsync()
    {
        var space = await AddAsync(new SpaceEntity { Name = "Other", Slug = $"o{Guid.NewGuid():N}"[..12], Json = "{}" });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(space.Id, CancellationToken.None));
        await PushAsync(space.Id, "1.0.1");

        return space.Id;
    }

    private Task PushAsync(int spaceId, string version, string packageId = PackageId) => PushAsync(spaceId, packageId, version, Zip(("index.html", version)));

    private Task PushAsync(int spaceId, string packageId, string version, byte[] bytes, bool replace = false)
    {
        var command = new PushBuiltInPackageCommand { SpaceId = spaceId, FileName = $"{packageId}.{version}.zip", Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length, Replace = replace };

        return Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());

                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private async Task<Person> AddPersonAsync(int spaceId, IEnumerable<Permission> holds = null, Func<IScopedUserRoleDataProvider, int, Task> limit = null)
    {
        var name = $"person-{Guid.NewGuid():N}";
        var account = await AddAsync(new UserAccount { UserName = name, NormalizedUserName = name.ToUpperInvariant(), DisplayName = "Person", PasswordHash = "-" });

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = name, SpaceId = spaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = account.Id });

            var role = new UserRole { Name = name, IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, (holds ?? WhatAPublisherHolds).Select(p => p.ToString()).ToList());

            var held = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = spaceId };
            await scopedRoles.AddAsync(held);

            if (limit != null) await limit(scopedRoles, held.Id);
        });

        return new Person(account.Id);
    }

    private async Task<Person> WithKeyAsync(Person person)
    {
        var key = await AddAsync(new UserAccountApiKey { UserAccountId = person.UserId, ApiKey = $"API-{Guid.NewGuid():N}", Description = "key" });

        return person with { ApiKeyId = key.Id };
    }

    private async Task<T> AddAsync<T>(T entity) where T : class, IEntity
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();
        });

        return entity;
    }

    private Task<T> ReadAsync<T>(Func<IRepository, Task<T>> read) => Run<IRepository, T>(read);

    private Task SqlAsync(FormattableString sql) => Run<SquidDbContext>(db => db.Database.ExecuteSqlAsync(sql));

    // ── People ────────────────────────────────────────────

    // A request of the person: the identity the authentication handlers build, on a flow and in a scope of its own.
    private Task<T> AsAsync<T>(Person person, Func<IMediator, Task<T>> send, Action<HttpContext> change = null)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => SendAsync(person, send, change));
    }

    private async Task<T> SendAsync<T>(Person person, Func<IMediator, Task<T>> send, Action<HttpContext> change = null)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var account = await ReadAsync(r => r.QueryNoTracking<UserAccount>(u => u.Id == person.UserId).SingleAsync());

        var identity = person.ApiKeyId is { } keyId
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, $"{person.UserId}"), new Claim(ClaimTypes.Name, account.UserName), new Claim(SquidClaimTypes.ApiKeyId, $"{keyId}")], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme)
            : new ClaimsIdentity(UserSessionClaims.Of(account), AuthenticationSchemeConstants.JwtSessionAuthenticationType);

        accessor.HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        change?.Invoke(accessor.HttpContext);

        await using var scope = CurrentScope.BeginLifetimeScope();

        return await send(scope.Resolve<IMediator>());
    }

    private Task<AppSetupDto> StartAsync(World world, Person person = null, Action<StartAppSetupCommand> change = null)
    {
        var command = new StartAppSetupCommand { SpaceId = world.SpaceId, Name = "Shop", MachineId = world.MachineId, PackageId = PackageId, Version = "1.0.0" };

        change?.Invoke(command);

        return AsAsync(person ?? world.Owner, async mediator => (await mediator.SendAsync<StartAppSetupCommand, StartAppSetupResponse>(command)).Data);
    }

    private Task<AppSetupDto> CancelAsync(World world, int setupId, Person person = null) => AsAsync(person ?? world.Owner, async mediator => (await mediator.SendAsync<CancelAppSetupCommand, CancelAppSetupResponse>(new CancelAppSetupCommand { SpaceId = world.SpaceId, SetupId = setupId })).Data);

    private Task<PublishAppResponseData> PublishDirectlyAsync(World world, Person person, string version, int? projectId = null) =>
        AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, Name = "Shop", MachineId = world.MachineId, PackageId = PackageId, Version = version })).Data);

    // ── Servers ───────────────────────────────────────────

    /// <summary>One server takes the run, as the job does: without a person around it.</summary>
    private Task AdvanceAsync(int setupId) => Run<IMediator>(mediator => mediator.SendAsync<AdvanceAppSetupCommand, AdvanceAppSetupResponse>(new AdvanceAppSetupCommand { SetupId = setupId }));

    // Whether the stop comes out as an exception is chance: after the run is waiting or over, a renewal may find first that nobody holds it any more, and then the server lets go without a word.
    private async Task RunQueuedUntilTheServerStopsAsync(string at)
    {
        Server.StopAt = at;

        var thrown = await Record.ExceptionAsync(RunQueuedAsync);

        Server.StoppedAt.ShouldBe(at, $"the server never came to the point it was to stop at; what ended the work instead: {thrown}");
    }

    private async Task<DateTimeOffset?> LeaseUntilAsync(int setupId) => (await StateAsync(setupId)).Run.LeaseUntil;

    // By the clock of the database, which is the one that decides who may take the run.
    private Task<TimeSpan> LeftOfTheLeaseAsync(int setupId) => ReadAsync(r => r.Database.SqlQuery<TimeSpan>($"SELECT lease_until - now() AS \"Value\" FROM app_setup_run WHERE id = {setupId}").SingleAsync());

    private async Task UntilTheLeaseIsRenewedAsync(int setupId, CancellationToken ct)
    {
        var before = await LeaseUntilAsync(setupId);
        var since = System.Diagnostics.Stopwatch.StartNew();

        while (await LeaseUntilAsync(setupId) <= before)
        {
            since.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30), $"app_setup_run.lease_until of run {setupId} never moved on from {before:O}: its holder does not renew every {Setting.RenewEvery}");

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    /// <summary>What another server does a while after the first one stopped: the minute sweep, and then the jobs it queued.</summary>
    private async Task AnotherServerGoesOnAsync()
    {
        Server.StartAgain();

        await SqlAsync($"UPDATE app_setup_run SET lease_until = now() - interval '1 second' WHERE status = 'Running'");
        await SweepAsync();
        await RunQueuedAsync();
    }

    private Task SweepAsync() => Run<IMediator>(mediator => mediator.SendAsync<SweepAppSetupsCommand, SweepAppSetupsResponse>(new SweepAppSetupsCommand()));

    // The jobs of the runs only; a deployment's job is left in the list for the test to look at.
    private async Task RunQueuedAsync()
    {
        var mine = Jobs.EnqueuedJobs.OfType<Expression<Func<IMediator, Task>>>().ToList();
        var others = Jobs.EnqueuedJobs.Where(job => job is not Expression<Func<IMediator, Task>>).ToList();

        Jobs.EnqueuedJobs.Clear();
        others.ForEach(Jobs.EnqueuedJobs.Enqueue);

        foreach (var job in mine) await Run<IMediator>(job.Compile());
    }

    private int DeploymentJobs => Jobs.EnqueuedJobs.Count(job => job is Expression<Func<IDeploymentTaskExecutor, Task>>);

    private async Task EndTaskAsync(int taskId, string state)
    {
        await SqlAsync($"UPDATE server_task SET state = {state}, completed_time = now() WHERE id = {taskId}");
        await Run<IAppSetupMaintenance>(setups => setups.ContinueAfterTaskAsync(taskId, CancellationToken.None));
    }

    private Task<AppSetupState> StateAsync(int setupId) => Run<IAppSetupDataProvider, AppSetupState>(data => data.FindAsync(setupId, CancellationToken.None));

    private sealed record Made(int Projects, int Releases, int Deployments, int Tasks);

    private async Task<Made> MadeAsync() => new(await CountAsync<Project>(), await CountAsync<ReleaseEntity>(), await CountAsync<Deployment>(), await CountAsync<ServerTask>());

    private Task<int> CountAsync<T>() where T : class, IEntity => ReadAsync(r => r.QueryNoTracking<T>().CountAsync());

    // ── A server that can stop ────────────────────────────

    public sealed class ServerStoppedException(string at) : Exception($"The server stopped: {at}");

    /// <summary>The installation's encryption key, which many have not set.</summary>
    private sealed class RemovableKey(IMasterKeyProvider inner, StoppableServer server) : IMasterKeyProvider
    {
        public MasterKeyEntry GetActiveKey() => server.HasNoKey ? null : inner.GetActiveKey();

        public MasterKeyEntry GetKey(int keyId) => inner.GetKey(keyId);

        public IReadOnlyList<MasterKeyEntry> GetAllKeys() => inner.GetAllKeys();
    }

    /// <summary>Once it stopped it writes nothing more, not even that it lets go: as a process that was killed.</summary>
    public sealed class StoppableServer
    {
        private volatile bool _isDown;

        /// <summary>The point it did stop at; null while it is up.</summary>
        public string StoppedAt { get; private set; }

        public string StopAt { get; set; }

        /// <summary>Runs at a point instead of a stop.</summary>
        public (string Point, Func<CancellationToken, Task> Do) Meanwhile { get; set; }

        /// <summary>The database does not answer the renewals.</summary>
        public bool CannotRenew { get; set; }

        public bool HasNoKey { get; set; }

        public void StartAgain()
        {
            StopAt = null;
            StoppedAt = null;
            Meanwhile = default;
            CannotRenew = false;
            HasNoKey = false;
            _isDown = false;
        }

        public void EnsureUp()
        {
            if (_isDown) throw new ServerStoppedException("down already");
        }

        public async Task ReachAsync(string point, CancellationToken ct = default)
        {
            Reach(point);

            if (Meanwhile.Point != point) return;

            var what = Meanwhile.Do;

            Meanwhile = default;

            await what(ct);
        }

        public void Reach(string point)
        {
            EnsureUp();

            if (StopAt != point) return;

            _isDown = true;
            StoppedAt = point;

            throw new ServerStoppedException(point);
        }
    }

    public sealed class StoppableJobs : MockSquidBackgroundJobClient, ISquidBackgroundJobClient
    {
        private readonly StoppableServer _server;

        public StoppableJobs(StoppableServer server)
        {
            _server = server;
            AsyncJobId = "job-1";
        }

        public List<DateTimeOffset> ScheduledFor { get; } = [];

        public new string Schedule<T>(Expression<Func<T, Task>> methodCall, DateTimeOffset enqueueAt, string queue = "default")
        {
            ScheduledFor.Add(enqueueAt);

            return AsyncJobId;
        }

        public new string Enqueue<T>(Expression<Func<T, Task>> methodCall, string queue = "default")
        {
            if (typeof(T) == typeof(IDeploymentTaskExecutor)) _server.Reach("deployment stored");

            return base.Enqueue(methodCall, queue);
        }
    }

    // The mapping of errors belongs to the API host, which is not here: AppSetupE2ETests runs with it.
    private sealed class EverythingIsARefusal : IRefusalReader
    {
        public string Read(Exception exception) => exception.Message;
    }

    public sealed class StoppableStore(IAppSetupStore inner, StoppableServer server) : IAppSetupStore
    {
        public Task<int?> AddAsync(AppSetupRun run, AppSetupExtras extras, AppSetupLimits limits, CancellationToken ct) => inner.AddAsync(run, extras, limits, ct);

        public Task<(bool IsHeld, string Value)> ReadVariablesAsync(int runId, int claim, CancellationToken ct) => inner.ReadVariablesAsync(runId, claim, ct);

        public async Task<int?> ClaimAsync(int runId, string owner, TimeSpan lease, int maxFailures, CancellationToken ct)
        {
            var claim = await inner.ClaimAsync(runId, owner, lease, maxFailures, ct);

            await server.ReachAsync("taken", ct);

            return claim;
        }

        public Task<bool> RenewAsync(int runId, int claim, TimeSpan lease, CancellationToken ct)
        {
            server.EnsureUp();

            return server.CannotRenew ? throw new IOException("the database does not answer") : inner.RenewAsync(runId, claim, lease, ct);
        }

        public Task ReleaseAsync(int runId, int claim, bool failed)
        {
            server.EnsureUp();

            return inner.ReleaseAsync(runId, claim, failed);
        }

        public async Task<bool> KeepFetchedAsync(int runId, int claim, AppSetupFetched fetched, CancellationToken ct)
        {
            await server.ReachAsync("source stored", ct);

            var isKept = await inner.KeepFetchedAsync(runId, claim, fetched, ct);

            await server.ReachAsync("source kept", ct);

            return isKept;
        }

        public async Task<bool> UseCopyAsync(NpgsqlTransaction transaction, int runId, int claim, string version, CancellationToken ct)
        {
            await server.ReachAsync("before the copy", ct);

            var isUsed = await inner.UseCopyAsync(transaction, runId, claim, version, ct);

            await server.ReachAsync("copy not committed", ct);

            return isUsed;
        }

        public async Task<bool> BeginPublishAsync(int runId, int claim, CancellationToken ct)
        {
            await server.ReachAsync("before the publish is counted", ct);

            var begun = await inner.BeginPublishAsync(runId, claim, ct);

            await server.ReachAsync("publish counted", ct);

            return begun;
        }

        public async Task WaitForDeploymentAsync(int runId, int claim, AppSetupDeployment deployment, CancellationToken ct)
        {
            await server.ReachAsync("deployment made", ct);
            await inner.WaitForDeploymentAsync(runId, claim, deployment, ct);
            await server.ReachAsync("waiting", ct);
        }

        public async Task<bool> RepairAsync(int runId, int claim, AppSetupRepair repair, CancellationToken ct)
        {
            await server.ReachAsync("before the repair", ct);

            var repaired = await inner.RepairAsync(runId, claim, repair, ct);

            await server.ReachAsync("repaired", ct);

            return repaired;
        }

        public async Task FinishAsync(int runId, int claim, AppSetupOutcome outcome, CancellationToken ct)
        {
            await server.ReachAsync("before the end is written", ct);
            await inner.FinishAsync(runId, claim, outcome, ct);
            await server.ReachAsync("ended", ct);
        }

        public Task<bool> TryCancelAsync(int runId, CancellationToken ct) => inner.TryCancelAsync(runId, ct);

        public Task<List<int>> WakeByTaskAsync(int taskId, CancellationToken ct) => inner.WakeByTaskAsync(taskId, ct);

        public Task<List<int>> WakeAllAsync(CancellationToken ct) => inner.WakeAllAsync(ct);

        public Task EndInterruptedAsync(int maxFailures, CancellationToken ct) => inner.EndInterruptedAsync(maxFailures, ct);

        public Task<List<int>> FindDueAsync(int limit, CancellationToken ct) => inner.FindDueAsync(limit, ct);

        public Task<List<int>> FindSpacesWithFinishedAsync(CancellationToken ct) => inner.FindSpacesWithFinishedAsync(ct);

        public Task<int> DeleteFinishedAsync(int spaceId, TimeSpan keep, int batch, CancellationToken ct) => inner.DeleteFinishedAsync(spaceId, keep, batch, ct);

        public Task<int> DeleteAllButLastAsync(int spaceId, int keep, int batch, CancellationToken ct) => inner.DeleteAllButLastAsync(spaceId, keep, batch, ct);
    }

    public sealed class StoppableDeployments(IDeploymentService inner, StoppableServer server) : IDeploymentService
    {
        public async Task<DeploymentCreatedEvent> CreateDeploymentAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default)
        {
            await server.ReachAsync("release made", cancellationToken);

            return await inner.CreateDeploymentAsync(command, cancellationToken);
        }

        public Task<DeploymentCreatedEvent> CreateDeploymentForTriggerAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default) => inner.CreateDeploymentForTriggerAsync(command, cancellationToken);

        public Task<DeploymentCreatedEvent> CreateTargetAutoDeploymentAsync(CreateDeploymentCommand command, SuccessfulTriggerDeployment baseline, CancellationToken cancellationToken = default) => inner.CreateTargetAutoDeploymentAsync(command, baseline, cancellationToken);

        public Task<DeploymentPreviewResult> PreviewDeploymentAsync(DeploymentRequestPayload deploymentRequestPayload, CancellationToken cancellationToken = default) => inner.PreviewDeploymentAsync(deploymentRequestPayload, cancellationToken);

        public Task<DeploymentPreviewResult> PreviewCreateDeploymentAsync(CreateDeploymentCommand command, CancellationToken cancellationToken = default) => inner.PreviewCreateDeploymentAsync(command, cancellationToken);

        public Task<GetDeploymentResponse> GetDeploymentByIdAsync(GetDeploymentRequest request, CancellationToken cancellationToken = default) => inner.GetDeploymentByIdAsync(request, cancellationToken);
    }
}
