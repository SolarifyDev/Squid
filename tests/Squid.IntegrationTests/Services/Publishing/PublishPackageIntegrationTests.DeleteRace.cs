using System.Data.Common;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Publishing;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>A version is deleted or overwritten while a release that selects it is being made, on two real connections: whoever comes second sees what the first did.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string BeforeTheRelease = "release";
    private const string BeforeItsPackages = "release_selected_package";

    [Theory]
    [InlineData("delete", BeforeTheRelease)]
    [InlineData("delete", BeforeItsPackages)]
    [InlineData("retention", BeforeTheRelease)]
    [InlineData("app delete", BeforeTheRelease)]
    [InlineData("app delete", BeforeItsPackages)]
    [InlineData("overwrite", BeforeTheRelease)]
    [InlineData("overwrite", BeforeItsPackages)]
    public async Task AVersionTakenAwayWhileItIsPublished_IsRefused(string how, string moment)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET source = {0}, published_date = now()", BuiltInPackageRecorder.AppSource));

        var before = await StoredAsync("1.0.0");
        var other = new Meanwhile(moment, () => TakeAwayAsync(how, before), await ConnectionStringAsync());

        await Run<IPublishService>(p => p.PublishAsync(PublishCommand(space), CancellationToken.None), other.Registration);

        (await other.TookItAwayAsync()).ShouldBeFalse();
        other.Waited.ShouldBe(how != "retention", "a person's delete waits, retention leaves the version for its next run");
        (await StoredAsync("1.0.0")).Sha256.ShouldBe(before.Sha256);
        (await SelectionsAsync("1.0.0")).ShouldBe(1);
    }

    [Fact]
    public async Task AVersionBeingDeletedWhenPublishingStarts_IsNotPublished()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        await using var deleting = new NpgsqlConnection(await ConnectionStringAsync());
        await deleting.OpenAsync();
        await using var transaction = await deleting.BeginTransactionAsync();
        await using (var delete = new NpgsqlCommand("DELETE FROM builtin_package WHERE version = '1.0.0'", deleting, transaction)) (await delete.ExecuteNonQueryAsync()).ShouldBe(1);

        var publishing = Task.Run(() => Run<IPublishService>(p => p.PublishAsync(PublishCommand(space), CancellationToken.None)));

        await WaitUntilBlockedOrDoneAsync(publishing, await ConnectionStringAsync());
        await transaction.CommitAsync();

        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => publishing);
        (await SelectionsAsync("1.0.0")).ShouldBe(0);
        (await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>().CountAsync())).ShouldBe(0);
    }

    // The release takes the version after whoever takes it away has started, right before the row itself goes. Taking the row in a transaction of its own would let the release in
    // here: the DELETE would wait for it and then go on with what it saw before.
    [Theory]
    [InlineData("delete")]
    [InlineData("app delete")]
    [InlineData("overwrite")]
    [InlineData("retention")]
    public async Task AReleaseMadeRightBeforeTheRowGoes_KeepsTheVersion(string how)
    {
        var (before, selection) = await SetUpUnusedVersionAsync();
        var taking = new TaskCompletionSource<Task<bool>>();
        var connection = await ConnectionStringAsync();
        Task release = null;

        async Task StartReleaseAsync()
        {
            var held = new TaskCompletionSource();

            release = Task.Run(() => WhileAReleaseIsMadeAsync(selection, async () =>
            {
                held.SetResult();
                await WaitUntilBlockedOrDoneAsync(await taking.Task, connection);
            }));

            await Task.WhenAny(held.Task, release);
        }

        var interceptor = new BeforeTheRowGoes(StartReleaseAsync, connection);

        taking.SetResult(Task.Run(() => TakeAwayAsync(how, before, interceptor.Registration)));

        (await await taking.Task).ShouldBeFalse();
        await release;
        (await StoredAsync("2.0.0")).Sha256.ShouldBe(before.Sha256);
        (await SelectionsAsync("2.0.0")).ShouldBe(1);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("app delete")]
    [InlineData("overwrite")]
    public async Task APersonTakingAVersionAway_WaitsAFewSecondsForARelease_ThenIsToldSo(string how)
    {
        var (before, selection) = await SetUpUnusedVersionAsync();

        await WhileAReleaseIsMadeAsync(selection, async () =>
        {
            var refusal = await Should.ThrowAsync<PackageVersionBusyException>(() => TakeAwayAsync(how, before).WaitAsync(NeverWaitsThisLong));

            refusal.Message.ShouldBe("Version 2.0.0 of package 'Acme.Web' is being used by a release that is being made right now; try again in a moment");
        });

        (await StoredAsync("2.0.0")).Sha256.ShouldBe(before.Sha256);
    }

    // None of these takes the version away from the release, so none waits for it, however long it takes.
    [Theory]
    [InlineData("another release")]
    [InlineData("publish")]
    [InlineData("keep")]
    [InlineData("restore")]
    [InlineData("retention")]
    [InlineData("clean-up")]
    public async Task WhileAReleaseIsMade_TheRestGoesOn(string what)
    {
        var (version, selection) = await SetUpUnusedVersionAsync();
        var space = await QueryAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Environment>().SingleAsync());

        if (what == "restore") await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET blob_deleted_date = now() WHERE id = {0}", version.Id));
        if (what == "clean-up") await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET delete_after_deploy = true, published_date = now() - interval '1 year' WHERE id = {0}; UPDATE server_task SET state = {1}", version.Id, Squid.Core.Services.Deployments.ServerTask.TaskState.Success));

        await WhileAReleaseIsMadeAsync(selection, () => GoOnAsync().WaitAsync(NeverWaitsThisLong));

        (await StoredAsync("2.0.0")).BlobDeletedDate.ShouldBeNull();

        if (what == "clean-up") (await Run<IBuiltInEphemeralPackageService, int>(e => e.ReleaseUnusedAsync(CancellationToken.None))).ShouldBe(1, "the next run takes what this one left");

        async Task GoOnAsync()
        {
            switch (what)
            {
                case "another release":
                    await Run<IReleaseSelectedPackageDataProvider>(p => p.InsertAllAsync([new ReleaseSelectedPackage { ReleaseId = selection.ReleaseId, ActionName = "Yet another step", FeedId = selection.FeedId, PackageReferenceName = PackageId, Version = "2.0.0" }]));
                    break;
                case "publish":
                    await Run<IPublishService>(p => p.PublishAsync(new PublishPackageCommand { SpaceId = version.SpaceId, PackageId = PackageId, Version = "2.0.0", EnvironmentId = space.Id, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } }, CancellationToken.None));
                    break;
                case "keep":
                    (await Run<IBuiltInPackageDataProvider, bool>(p => p.KeepAsync(version.Id, CancellationToken.None))).ShouldBeTrue();
                    break;
                case "restore":
                    await Run<IBuiltInPackageDataProvider>(p => p.RestoreContentAsync(version.Id, version, CancellationToken.None));
                    break;
                case "retention":
                    (await TakeAwayAsync(what, version)).ShouldBeFalse();
                    break;
                default:
                    (await Run<IBuiltInEphemeralPackageService, int>(e => e.ReleaseUnusedAsync(CancellationToken.None))).ShouldBe(0);
                    break;
            }
        }
    }

    // Publishing commits the release and then makes the deployment: in between nothing is held and nothing runs yet.
    [Theory]
    [InlineData("1 minute", false, 0)]
    [InlineData("11 minutes", false, 1)]
    [InlineData("1 minute", true, 1)]
    public async Task ANewReleaseWithoutADeployment_KeepsTheFile_ForAWhile(string age, bool wasDeployed, int removed)
    {
        var (version, selection) = await SetUpUnusedVersionAsync();

        await Run<IReleaseSelectedPackageDataProvider>(p => p.InsertAllAsync([selection]));
        await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET delete_after_deploy = true, published_date = now() - interval '1 year' WHERE id = {0}; UPDATE server_task SET state = 'Success'; UPDATE release SET created_date = now() - {1}::interval", version.Id, age));

        if (wasDeployed) await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE deployment SET release_id = {0}", selection.ReleaseId));
        else await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("DELETE FROM deployment WHERE release_id = {0}", selection.ReleaseId));

        (await Run<IBuiltInEphemeralPackageService, int>(e => e.ReleaseUnusedAsync(CancellationToken.None))).ShouldBe(removed);
        ((await StoredAsync("2.0.0")).BlobDeletedDate != null).ShouldBe(removed == 1);
    }

    // An overwrite takes the file's lock and then the row, so a delete must never want the file while it still has the row.
    [Fact]
    public async Task ADelete_LetsGoOfTheRowBeforeItWaitsForTheFile()
    {
        var (version, _) = await SetUpUnusedVersionAsync();
        var connection = await ConnectionStringAsync();
        Task<bool> deleting = null;

        await Run<IBuiltInBlobLock>(l => l.RunAsync(version.StoreId, version.BlobKey, async () =>
        {
            deleting = Task.Run(() => TakeAwayAsync("delete", version));

            await WaitUntilBlockedOrDoneAsync(deleting, connection);

            deleting.IsCompleted.ShouldBeFalse("the delete must wait for the file");
            (await QueryAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.Version == "2.0.0").AnyAsync())).ShouldBeFalse("the row must be gone for good by then");
        }, CancellationToken.None));

        (await deleting).ShouldBeTrue();
    }

    [Fact]
    public async Task HoldingAVersionWithoutATransaction_IsRefused()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => Run<IBuiltInPackageVersionLock>(l => l.HoldAsync([new ReleaseSelectedPackage { FeedId = 1, PackageReferenceName = PackageId, Version = "1.0.0" }], CancellationToken.None)));
    }

    // A reference that names no stored package may be a variable that means this one, so it holds the version as well. Another package or version keeps nobody waiting.
    [Theory]
    [InlineData("Acme.Web", "2.0.0", false)]
    [InlineData("acme.web", "2.0.0", false)]
    [InlineData("#{AppPackage}", "2.0.0", false)]
    [InlineData("", "2.0.0", false)]
    [InlineData("Acme.Api", "2.0.0", true)]
    [InlineData("Acme.Web", "3.0.0", true)]
    public async Task AVersionDeletedWhileAnOrdinaryReleaseSelectsIt_WaitsAndIsRefused(string reference, string selected, bool deleted)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var release = (await PublishAsync(space, "1.0.0")).ReleaseId;

        await PushAsync(space.SpaceId, StaticSite("<h1>two</h1>"), "2.0.0");

        var version = await StoredAsync("2.0.0");

        await Run<IRepository, IUnitOfWork>(async (r, u) =>
        {
            await r.InsertAsync(new BuiltInPackage { SpaceId = version.SpaceId, FeedId = version.FeedId, PackageId = "Acme.Api", Version = "9.0.0", FileExtension = version.FileExtension, SizeBytes = version.SizeBytes, Sha256 = version.Sha256, StoreId = version.StoreId, BlobKey = version.BlobKey, PublishedDate = version.PublishedDate, PublishedBy = version.PublishedBy, Source = version.Source });
            await u.SaveChangesAsync();
        });

        var other = new Meanwhile(BeforeItsPackages, () => TakeAwayAsync("delete", version), await ConnectionStringAsync());
        var selection = new ReleaseSelectedPackage { ReleaseId = release, ActionName = "Another step", FeedId = version.FeedId, PackageReferenceName = reference, Version = selected };

        await Run<IReleaseSelectedPackageDataProvider>(p => p.InsertAllAsync([selection]), other.Registration);

        (await other.TookItAwayAsync()).ShouldBe(deleted);
        other.Waited.ShouldBe(!deleted);
        (await SelectionsAsync(selected)).ShouldBe(1);
    }

    // As before: a release may name a version that is not stored, and one of a feed that is not the built-in one.
    [Fact]
    public async Task AnOrdinaryReleaseNamingAVersionThatIsNotStored_IsStillKept()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var release = (await PublishAsync(space, "1.0.0")).ReleaseId;
        var feed = (await StoredAsync("1.0.0")).FeedId;

        await Run<IReleaseSelectedPackageDataProvider>(p => p.InsertAllAsync([new ReleaseSelectedPackage { ReleaseId = release, ActionName = "A", FeedId = feed, PackageReferenceName = PackageId, Version = "7.7.7" }, new ReleaseSelectedPackage { ReleaseId = release, ActionName = "B", FeedId = 424242, PackageReferenceName = "nginx", Version = "7.7.7" }]));

        (await SelectionsAsync("7.7.7")).ShouldBe(2);
    }

    private static readonly TimeSpan NeverWaitsThisLong = TimeSpan.FromSeconds(30);

    /// <summary>An app published at 1.0.0 and a stored 2.0.0 no release uses yet, with the selection a release would make of it.</summary>
    private async Task<(BuiltInPackage Version, ReleaseSelectedPackage Selection)> SetUpUnusedVersionAsync()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        var release = (await PublishAsync(space, "1.0.0")).ReleaseId;

        await PushAsync(space.SpaceId, StaticSite("<h1>two</h1>"), "2.0.0");
        await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET source = {0}, published_date = now() WHERE version = '2.0.0'", BuiltInPackageRecorder.AppSource));

        var version = await StoredAsync("2.0.0");

        return (version, new ReleaseSelectedPackage { ReleaseId = release, ActionName = "Another step", FeedId = version.FeedId, PackageReferenceName = PackageId, Version = "2.0.0" });
    }

    /// <summary>Makes a release that uses the version, on a connection of its own, and commits it when <paramref name="meanwhile"/> is over.</summary>
    private Task WhileAReleaseIsMadeAsync(ReleaseSelectedPackage selection, Func<Task> meanwhile)
    {
        return Run<IRepository, IReleaseSelectedPackageDataProvider>(async (repository, selections) =>
        {
            await using var transaction = await repository.Database.BeginTransactionAsync();

            await selections.InsertAllAsync([selection]);
            await meanwhile();
            await transaction.CommitAsync();
        });
    }

    private static PublishPackageCommand PublishCommand(Space space) => new() { SpaceId = space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } };

    private Task<BuiltInPackage> StoredAsync(string version) => QueryAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.Version == version).SingleAsync());

    private Task<int> SelectionsAsync(string version) => QueryAsync(r => r.QueryNoTracking<ReleaseSelectedPackage>(p => p.Version == version).CountAsync());

    /// <summary>True when the version is gone or has other bytes now.</summary>
    private async Task<bool> TakeAwayAsync(string how, BuiltInPackage version, Action<ContainerBuilder> registration = null)
    {
        try
        {
            switch (how)
            {
                case "delete":
                    await Run<IBuiltInPackageDeletionService>(d => d.DeleteVersionAsync(new DeleteBuiltInPackageVersionCommand { SpaceId = version.SpaceId, PackageId = PackageId, Version = version.Version }, CancellationToken.None), registration);
                    return true;
                case "retention":
                    return await Run<IBuiltInPackageDeletionService, bool>(d => d.TryDeleteAsync(version.Id, CancellationToken.None), registration);
                case "app delete":
                    return await Run<IBuiltInPackageDeletionService, bool>(d => d.TryDeleteAppVersionAsync(version, version.PublishedBy, DateTimeOffset.UtcNow.AddHours(-1), CancellationToken.None), registration);
                default:
                    await Run<IBuiltInPackagePushService>(p => p.PushAsync(new PushBuiltInPackageCommand { SpaceId = version.SpaceId, FileName = $"{PackageId}.{version.Version}.zip", Version = version.Version, Replace = true, Content = new MemoryStream(StaticSite("<h1>other</h1>")) }, CancellationToken.None), registration);
                    return true;
            }
        }
        catch (PackageVersionInUseException)
        {
            return false;
        }
    }

    // Goes on once the task waits for a lock of the database, or is done because nothing held it.
    private static async Task WaitUntilBlockedOrDoneAsync(Task task, string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var waiting = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);

        for (var attempt = 0; attempt < 600 && !task.IsCompleted; attempt++)
        {
            if ((long)await waiting.ExecuteScalarAsync() > 0) return;

            await Task.Delay(50);
        }

        task.IsCompleted.ShouldBeTrue("the other connection neither finished nor waited for a lock within 30 s: look at pg_stat_activity");
    }

    /// <summary>Starts something on a connection of its own, once, right before the first INSERT into a table is sent, and lets the INSERT go on when it is done or waits for a lock.</summary>
    private sealed class Meanwhile(string table, Func<Task<bool>> act, string connectionString) : DbCommandInterceptor
    {
        private Task<bool> _acting;

        public bool Waited { get; private set; }

        public Task<bool> TookItAwayAsync() => _acting ?? throw new InvalidOperationException($"Nothing was inserted into {table}");

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (_acting == null && (command.CommandText.Contains($"INSERT INTO {table} (") || command.CommandText.Contains($"INSERT INTO \"{table}\" (")))
            {
                _acting = Task.Run(act, CancellationToken.None);
                await WaitUntilBlockedOrDoneAsync(_acting, connectionString);
                Waited = !_acting.IsCompleted;
            }

            return result;
        }

        public void Registration(ContainerBuilder builder) => RegisterWith(builder, connectionString, this);
    }

    /// <summary>Runs something once, right before the command that deletes or overwrites a version is sent.</summary>
    private sealed class BeforeTheRowGoes(Func<Task> act, string connectionString) : DbCommandInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_ran && (command.CommandText.Contains("DELETE FROM builtin_package ") || command.CommandText.Contains("UPDATE builtin_package SET file_extension")))
            {
                _ran = true;
                await act();
            }

            return result;
        }

        public void Registration(ContainerBuilder builder) => RegisterWith(builder, connectionString, this);
    }

    private static void RegisterWith(ContainerBuilder builder, string connectionString, IInterceptor interceptor)
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().AddInterceptors(interceptor).Options;

        builder.Register(c => new SquidDbContext(options, new Squid.Core.Services.Identity.InternalUser(), c.Resolve<Squid.Core.Services.Events.IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
    }
}
