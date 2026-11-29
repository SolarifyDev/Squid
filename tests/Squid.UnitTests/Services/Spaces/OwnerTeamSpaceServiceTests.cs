using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Mappings;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Spaces;

namespace Squid.UnitTests.Services.Spaces;

public sealed class OwnerTeamSpaceServiceTests : IAsyncLifetime
{
    private const int OtherSpaceId = 1;
    private const int OwnerRoleId = 2;
    private const int OwnerUserId = 3;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"squid-owner-team-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.AddRange(new Space { Id = OtherSpaceId, Name = "Other", Slug = "other" },
            new UserRole { Id = OwnerRoleId, Name = "Space Owner", IsBuiltIn = true },
            new UserAccount { Id = OwnerUserId, UserName = "owner", NormalizedUserName = "OWNER", DisplayName = "Owner", PasswordHash = "unused" });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        File.Delete(_databasePath);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_WithOwnerUsers_KeepsAutoTeamInvisibleUntilOwnershipIsCommitted(bool useExistingTransaction)
    {
        var teamSaved = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeCreation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new AfterSave(async db =>
        {
            var team = db.ChangeTracker.Entries<Team>().SingleOrDefault()?.Entity;
            if (team != null && teamSaved.TrySetResult(team.Id))
                await resumeCreation.Task.WaitAsync(TestTimeout);
        });
        await using var writerDb = CreateDbContext(interceptor);
        await using var readerDb = CreateDbContext();
        await using var outerTransaction = useExistingTransaction ? await writerDb.Database.BeginTransactionAsync() : null;
        var readerRepository = new EfRepository(readerDb);
        var readerTeams = new TeamDataProvider(readerDb, readerRepository);
        var creation = CreateService(writerDb).CreateAsync(CreateCommand());

        List<Team> visibleTeams;
        int teamId;
        try
        {
            var completed = await Task.WhenAny(teamSaved.Task, creation).WaitAsync(TestTimeout);
            if (completed == creation)
                await creation;

            teamId = await teamSaved.Task.WaitAsync(TestTimeout);
            visibleTeams = await readerTeams.GetAllBySpaceAsync(OtherSpaceId);
        }
        finally
        {
            resumeCreation.TrySetResult();
            await creation.WaitAsync(TestTimeout);
        }

        visibleTeams.ShouldNotContain(team => team.Id == teamId,
            "the second connection can see the auto-owner team before ownership is linked");

        var created = await creation;
        if (outerTransaction != null)
        {
            writerDb.Database.CurrentTransaction.ShouldBeSameAs(outerTransaction);
            (await readerRepository.QueryNoTracking<Team>().AnyAsync(t => t.Id == teamId)).ShouldBeFalse();
            (await readerRepository.QueryNoTracking<ScopedUserRole>().AnyAsync(r => r.TeamId == teamId)).ShouldBeFalse();
            await outerTransaction.CommitAsync();
        }

        var team = await readerRepository.QueryNoTracking<Team>().SingleAsync(t => t.Id == teamId);
        team.SpaceId.ShouldBe(0);
        var space = await readerRepository.QueryNoTracking<Space>().SingleAsync(s => s.Id == created.Id);
        space.OwnerTeamId.ShouldBe(team.Id);
        var role = await readerRepository.QueryNoTracking<ScopedUserRole>().SingleAsync(r => r.TeamId == team.Id);
        role.UserRoleId.ShouldBe(OwnerRoleId);
        role.SpaceId.ShouldBe(space.Id);
        (await readerTeams.GetAllBySpaceAsync(OtherSpaceId)).ShouldNotContain(t => t.Id == teamId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_WhenOwnerLinkSaveThrows_RollsBackAutoTeamWritesAndDetachesThem(bool useExistingTransaction)
    {
        var failure = new InvalidOperationException("Owner link save failed");
        var interceptor = new AfterSave(db => db.ChangeTracker.Entries<Space>().Any(e => e.Entity.OwnerTeamId.HasValue)
            ? Task.FromException(failure)
            : Task.CompletedTask);
        await using var writerDb = CreateDbContext(interceptor);
        await using var readerDb = CreateDbContext();
        await using var outerTransaction = useExistingTransaction ? await writerDb.Database.BeginTransactionAsync() : null;

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => CreateService(writerDb).CreateAsync(CreateCommand()));

        thrown.ShouldBeSameAs(failure);
        writerDb.ChangeTracker.Entries().Where(e => e.Entity is Space or Team or ScopedUserRole).ShouldBeEmpty();
        if (outerTransaction != null)
        {
            writerDb.Database.CurrentTransaction.ShouldBeSameAs(outerTransaction);
            await outerTransaction.CommitAsync();
        }

        // The space insert precedes the auto-team operation and survives its rollback.
        var space = await readerDb.Set<Space>().AsNoTracking().SingleAsync(s => s.Slug == "new-space");
        space.OwnerTeamId.ShouldBeNull();
        (await readerDb.Set<Team>().AnyAsync()).ShouldBeFalse();
        (await readerDb.Set<ScopedUserRole>().AnyAsync()).ShouldBeFalse();
    }

    private static CreateSpaceCommand CreateCommand() => new() { Name = "New Space", Slug = "new-space", OwnerUserIds = [OwnerUserId] };

    private static SpaceService CreateService(SquidDbContext db)
    {
        var repository = new EfRepository(db);
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<SpaceMapping>()).CreateMapper();
        return new SpaceService(mapper, new SpaceDataProvider(db, repository), repository,
            new TeamDataProvider(db, repository), new ScopedUserRoleDataProvider(db, repository),
            new UserRoleDataProvider(db, repository), Mock.Of<IBuiltInFeedProvisioner>());
    }

    private SquidDbContext CreateDbContext(params IInterceptor[] interceptors)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = _databasePath, Pooling = false }.ToString();
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseSqlite(connectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(interceptors)
            .Options;
        return new SquidDbContext(options);
    }

    private sealed class AfterSave(Func<DbContext, Task> callback) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            await callback(eventData.Context);
            return result;
        }
    }
}
