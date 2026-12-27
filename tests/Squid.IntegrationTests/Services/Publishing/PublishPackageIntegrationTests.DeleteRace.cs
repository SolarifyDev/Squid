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
    public async Task AVersionTakenAwayWhileItIsPublished_WaitsAndIsRefused(string how, string moment)
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite(), "1.0.0");

        await Run<IRepository>(r => r.Database.ExecuteSqlRawAsync("UPDATE builtin_package SET source = {0}, published_date = now()", BuiltInPackageRecorder.AppSource));

        var before = await StoredAsync("1.0.0");
        var other = new Meanwhile(moment, () => TakeAwayAsync(how, before), await ConnectionStringAsync());

        await Run<IPublishService>(p => p.PublishAsync(PublishCommand(space), CancellationToken.None), other.Registration);

        (await other.TookItAwayAsync()).ShouldBeFalse();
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

    private static PublishPackageCommand PublishCommand(Space space) => new() { SpaceId = space.SpaceId, PackageId = PackageId, Version = "1.0.0", EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } };

    private Task<BuiltInPackage> StoredAsync(string version) => QueryAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.Version == version).SingleAsync());

    private Task<int> SelectionsAsync(string version) => QueryAsync(r => r.QueryNoTracking<ReleaseSelectedPackage>(p => p.Version == version).CountAsync());

    /// <summary>True when the version is gone or has other bytes now.</summary>
    private async Task<bool> TakeAwayAsync(string how, BuiltInPackage version)
    {
        try
        {
            switch (how)
            {
                case "delete":
                    await Run<IBuiltInPackageDeletionService>(d => d.DeleteVersionAsync(new DeleteBuiltInPackageVersionCommand { SpaceId = version.SpaceId, PackageId = PackageId, Version = version.Version }, CancellationToken.None));
                    return true;
                case "retention":
                    return await Run<IBuiltInPackageDeletionService, bool>(d => d.TryDeleteAsync(version.Id, CancellationToken.None));
                case "app delete":
                    return await Run<IBuiltInPackageRemover, bool>(d => d.DeleteAppVersionIfUnusedAsync(version.Id, version.PublishedBy, DateTimeOffset.UtcNow.AddHours(-1), CancellationToken.None));
                default:
                    await Run<IBuiltInPackagePushService>(p => p.PushAsync(new PushBuiltInPackageCommand { SpaceId = version.SpaceId, FileName = $"{PackageId}.{version.Version}.zip", Version = version.Version, Replace = true, Content = new MemoryStream(StaticSite("<h1>other</h1>")) }, CancellationToken.None));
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

        public void Registration(ContainerBuilder builder)
        {
            var options = new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().AddInterceptors(this).Options;

            builder.Register(c => new SquidDbContext(options, new Squid.Core.Services.Identity.InternalUser(), c.Resolve<Squid.Core.Services.Events.IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
        }
    }
}
