using System.Linq;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Mappings;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Core.Services.Teams.Exceptions;

namespace Squid.UnitTests.Services.Teams;

public sealed class TeamVisibilityTests : IAsyncLifetime
{
    private const int SpaceA = 5;
    private const int SpaceB = 6;
    private const int OwnerA = 11;
    private const int OwnerB = 12;
    private const int TeamA = 21;
    private const int TeamB = 22;
    private const int Everyone = 31;
    private const int Administrators = 32;

    private readonly SquidDbContext _db = new(new DbContextOptionsBuilder<SquidDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly TeamService _teams;
    private readonly UserRoleService _roles;

    public TeamVisibilityTests()
    {
        var repository = new EfRepository(_db);
        var teamProvider = new TeamDataProvider(_db, repository);
        var roleProvider = new ScopedUserRoleDataProvider(_db, repository);
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<TeamMapping>()).CreateMapper();
        _teams = new TeamService(mapper, teamProvider, repository, roleProvider);
        _roles = new UserRoleService(Mock.Of<IUserRoleDataProvider>(), roleProvider, teamProvider,
            Mock.Of<IAuthorizationService>(), Mock.Of<ICurrentUser>());
    }

    public async Task InitializeAsync()
    {
        _db.AddRange(
            new Space { Id = SpaceA, Name = "A", Slug = "a", OwnerTeamId = OwnerA },
            new Space { Id = SpaceB, Name = "B", Slug = "b", OwnerTeamId = OwnerB },
            new Space { Id = 7, Name = "No Owner", Slug = "no-owner" },
            new Team { Id = OwnerA, Name = "Space Owners (A)", SpaceId = 0, IsBuiltIn = true },
            new Team { Id = OwnerB, Name = "Space Owners (B)", SpaceId = 0, IsBuiltIn = true },
            new Team { Id = TeamA, Name = "A Operators", SpaceId = SpaceA },
            new Team { Id = TeamB, Name = "B Operators", SpaceId = SpaceB },
            new Team { Id = Everyone, Name = "Everyone", SpaceId = 0, IsBuiltIn = true },
            new Team { Id = Administrators, Name = "Squid Administrators", SpaceId = 0, IsBuiltIn = true },
            new UserAccount { Id = 41, UserName = "owner-a", NormalizedUserName = "OWNER-A", DisplayName = "Owner A", PasswordHash = "unused" },
            new UserAccount { Id = 42, UserName = "owner-b", NormalizedUserName = "OWNER-B", DisplayName = "Owner B", PasswordHash = "unused" },
            new TeamMember { TeamId = OwnerA, UserId = 41 },
            new TeamMember { TeamId = OwnerB, UserId = 42 },
            new ScopedUserRole { Id = 51, TeamId = OwnerA, UserRoleId = 1, SpaceId = SpaceA },
            new ScopedUserRole { Id = 52, TeamId = OwnerB, UserRoleId = 1, SpaceId = SpaceB });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    [Theory]
    [InlineData(SpaceA, OwnerA, TeamA)]
    [InlineData(SpaceB, OwnerB, TeamB)]
    public async Task List_ReturnsOwnTeamsAndSharedSystemTeams(int spaceId, int ownerId, int spaceTeamId)
    {
        var teams = await _teams.GetAllBySpaceAsync(spaceId);

        teams.Select(team => team.Id).OrderBy(id => id).ShouldBe(new[] { ownerId, spaceTeamId, Everyone, Administrators });
    }

    [Theory]
    [InlineData(OwnerB)]
    [InlineData(TeamB)]
    public async Task Details_OtherSpaceTeam_IsNotFound(int teamId)
    {
        var exception = await Should.ThrowAsync<TeamNotFoundException>(() => _teams.GetByIdAsync(teamId, spaceId: SpaceA));
        exception.TeamId.ShouldBe(teamId);
    }

    [Theory]
    [InlineData(OwnerB)]
    [InlineData(TeamB)]
    public async Task Members_OtherSpaceTeam_IsNotFound(int teamId)
    {
        var exception = await Should.ThrowAsync<TeamNotFoundException>(() => _teams.GetMembersAsync(teamId, spaceId: SpaceA));
        exception.TeamId.ShouldBe(teamId);
    }

    [Theory]
    [InlineData(OwnerB)]
    [InlineData(TeamB)]
    public async Task Roles_OtherSpaceTeam_IsNotFound(int teamId)
    {
        var exception = await Should.ThrowAsync<TeamNotFoundException>(() => _roles.GetTeamRolesAsync(teamId, spaceId: SpaceA));
        exception.TeamId.ShouldBe(teamId);
    }

    [Theory]
    [InlineData(SpaceA, OwnerA, 41, 51, SpaceA)]
    [InlineData(SpaceB, OwnerB, 42, 52, SpaceB)]
    [InlineData(null, OwnerB, 42, 52, SpaceB)]
    public async Task OwnerTeam_IsReadableInItsOwnSpaceAndSystemContext(int? spaceId, int teamId, int userId, int roleId, int roleSpaceId)
    {
        (await _teams.GetByIdAsync(teamId, spaceId: spaceId)).Id.ShouldBe(teamId);
        (await _teams.GetMembersAsync(teamId, spaceId: spaceId)).ShouldHaveSingleItem().UserId.ShouldBe(userId);
        var role = (await _roles.GetTeamRolesAsync(teamId, spaceId: spaceId)).ShouldHaveSingleItem();
        role.Id.ShouldBe(roleId);
        role.SpaceId.ShouldBe(roleSpaceId);
    }

    [Fact]
    public async Task SystemTeamQuery_ReturnsOwnerTeamThatSpaceVisibilityHides()
    {
        var provider = new TeamDataProvider(_db, new EfRepository(_db));

        var systemTeams = await provider.GetAllSystemTeamsAsync();
        systemTeams.ShouldContain(t => t.Id == OwnerA);
        systemTeams.ShouldAllBe(t => t.SpaceId == 0);

        var otherSpaceVisibleOwnerTeams = (await provider.GetAllBySpaceAsync(SpaceB))
            .Where(t => t.Id == OwnerA)
            .ToList();
        otherSpaceVisibleOwnerTeams.ShouldBeEmpty("owner teams are hidden from every other space");
    }

    [Theory]
    [InlineData(Everyone)]
    [InlineData(Administrators)]
    public async Task SharedSystemTeam_IsReadableFromASpace(int teamId)
    {
        (await _teams.GetByIdAsync(teamId, spaceId: SpaceA)).Id.ShouldBe(teamId);
        (await _teams.GetMembersAsync(teamId, spaceId: SpaceA)).ShouldBeEmpty();
        (await _roles.GetTeamRolesAsync(teamId, spaceId: SpaceA)).ShouldBeEmpty();
    }
}
