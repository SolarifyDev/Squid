using Microsoft.EntityFrameworkCore;
using System.Linq;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Octopus;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.OctopusImport;

public class OctopusImportDestinationDataProviderTests
{
    [Fact]
    public async Task GetResourcesAsync_ReturnsSupportedResourcesFromDestinationSpaceAndGlobalTeams()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        db.Set<Project>().AddRange(
            new Project { Id = 1, SpaceId = 7, Name = "Project", Slug = "project" },
            new Project { Id = 2, SpaceId = 8, Name = "Other Project", Slug = "other-project" });
        db.Set<ProjectGroup>().Add(new ProjectGroup { Id = 3, SpaceId = 7, Name = "Group", Slug = "group" });
        db.Set<DeploymentEnvironment>().Add(new DeploymentEnvironment { Id = 4, SpaceId = 7, Name = "Development", Slug = "development" });
        db.Set<Lifecycle>().Add(new Lifecycle { Id = 5, SpaceId = 7, Name = "Default Lifecycle", Slug = "default-lifecycle" });
        db.Set<ExternalFeed>().Add(new ExternalFeed
        {
            Id = 6,
            SpaceId = 7,
            Name = "Docker",
            Slug = "docker",
            Password = "must-not-be-read"
        });
        db.Set<Team>().AddRange(
            new Team { Id = 7, SpaceId = 7, Name = "Operators" },
            new Team { Id = 8, SpaceId = 0, Name = "Administrators", IsBuiltIn = true },
            new Team { Id = 9, SpaceId = 8, Name = "Other Team" });
        db.Set<Machine>().Add(new Machine
        {
            Id = 10,
            SpaceId = 7,
            Name = "Worker",
            Slug = "worker",
            Endpoint = """{"Password":"must-not-be-read"}"""
        });
        db.Set<DeploymentAccount>().Add(new DeploymentAccount
        {
            Id = 11,
            SpaceId = 7,
            Name = "AWS",
            Slug = "aws",
            Credentials = """{"SecretKey":"must-not-be-read"}"""
        });
        await db.SaveChangesAsync();

        var resources = await provider.GetResourcesAsync(7);

        resources.Count.ShouldBe(9);
        resources.Select(x => (x.Kind, x.Id)).ShouldBe(
        [
            (OctopusResourceKind.Project, 1),
            (OctopusResourceKind.ProjectGroup, 3),
            (OctopusResourceKind.Environment, 4),
            (OctopusResourceKind.Lifecycle, 5),
            (OctopusResourceKind.Feed, 6),
            (OctopusResourceKind.Team, 7),
            (OctopusResourceKind.Team, 8),
            (OctopusResourceKind.Machine, 10),
            (OctopusResourceKind.Account, 11)
        ]);
        resources.All(x => x.SpaceId == 0 || x.SpaceId == 7).ShouldBeTrue();
    }

    [Fact]
    public async Task GetResourcesAsync_Teams_CarryBuiltInFlagAndCurrentMemberCount()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        db.Set<Team>().AddRange(
            new Team { Id = 1, SpaceId = 7, Name = "Approvers" },
            new Team { Id = 2, SpaceId = 0, Name = "Everyone", IsBuiltIn = true },
            new Team { Id = 3, SpaceId = 7, Name = "Empty" });
        db.Set<TeamMember>().AddRange(
            new TeamMember { TeamId = 1, UserId = 10 },
            new TeamMember { TeamId = 1, UserId = 11 },
            new TeamMember { TeamId = 2, UserId = 10 },
            new TeamMember { TeamId = 99, UserId = 10 });
        await db.SaveChangesAsync();

        var teams = (await provider.GetResourcesAsync(7)).Where(r => r.Kind == OctopusResourceKind.Team).ToDictionary(r => r.Id);

        teams[1].MemberCount.ShouldBe(2);
        teams[1].IsBuiltIn.ShouldBeFalse();
        teams[2].MemberCount.ShouldBe(1);
        teams[2].IsBuiltIn.ShouldBeTrue();
        teams[3].MemberCount.ShouldBe(0);
    }

    [Fact]
    public async Task GetResourcesAsync_Teams_CarryAMemberFingerprintThatTracksWhoTheMembersAre()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        // Teams 1 and 2 hold the same members inserted in a different order; team 3 has the same COUNT as
        // team 1 but one member swapped. Only membership (not order, not count) may drive the fingerprint.
        db.Set<Team>().AddRange(
            new Team { Id = 1, SpaceId = 7, Name = "Approvers" },
            new Team { Id = 2, SpaceId = 7, Name = "Same members" },
            new Team { Id = 3, SpaceId = 7, Name = "Swapped member" },
            new Team { Id = 4, SpaceId = 7, Name = "Empty" });
        db.Set<TeamMember>().AddRange(
            new TeamMember { TeamId = 1, UserId = 10 },
            new TeamMember { TeamId = 1, UserId = 11 },
            new TeamMember { TeamId = 2, UserId = 11 },
            new TeamMember { TeamId = 2, UserId = 10 },
            new TeamMember { TeamId = 3, UserId = 10 },
            new TeamMember { TeamId = 3, UserId = 12 });
        await db.SaveChangesAsync();

        var teams = (await provider.GetResourcesAsync(7)).ToDictionary(r => r.Id);

        teams[1].MemberFingerprint.ShouldNotBeNullOrWhiteSpace();
        teams[2].MemberFingerprint.ShouldBe(teams[1].MemberFingerprint);
        teams[3].MemberCount.ShouldBe(teams[1].MemberCount);
        teams[3].MemberFingerprint.ShouldNotBe(teams[1].MemberFingerprint);
        teams[4].MemberFingerprint.ShouldBe(OctopusImportTeamMembership.Fingerprint([]));
        teams[1].MemberFingerprint.ShouldBe(OctopusImportTeamMembership.Fingerprint([11, 10]));
    }

    [Theory]
    [InlineData(new[] { 1, 2, 3 }, new[] { 3, 1, 2 }, true)]
    [InlineData(new[] { 1, 2 }, new[] { 1, 3 }, false)]
    [InlineData(new[] { 12 }, new[] { 1, 2 }, false)]
    [InlineData(new int[0], new int[0], true)]
    [InlineData(new int[0], new[] { 1 }, false)]
    public void Fingerprint_DependsOnlyOnTheSetOfMembers(int[] left, int[] right, bool expectEqual)
    {
        var equal = OctopusImportTeamMembership.Fingerprint(left) == OctopusImportTeamMembership.Fingerprint(right);

        equal.ShouldBe(expectEqual);
    }

    [Fact]
    public async Task GetResourcesAsync_NonTeamResources_HaveNoMemberCount()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        db.Set<ProjectGroup>().Add(new ProjectGroup { Id = 3, SpaceId = 7, Name = "Group", Slug = "group" });
        await db.SaveChangesAsync();

        var group = (await provider.GetResourcesAsync(7)).Single();

        group.MemberCount.ShouldBeNull();
        group.MemberFingerprint.ShouldBeNull();
        group.IsBuiltIn.ShouldBeFalse();
    }

    [Fact]
    public async Task GetResourcesAsync_Feeds_CarryBuiltInFlag_AndExcludeLegacyBuiltInWithUri()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        db.Set<ExternalFeed>().AddRange(
            new ExternalFeed { Id = 1, SpaceId = 7, FeedType = "BuiltIn", FeedUri = "", Name = "Built-in feed", Slug = "builtin" },
            new ExternalFeed { Id = 2, SpaceId = 7, FeedType = "NuGet", FeedUri = "https://nuget.example.com", Name = "NuGet", Slug = "nuget" },
            new ExternalFeed { Id = 3, SpaceId = 8, FeedType = "BuiltIn", FeedUri = "", Name = "Other built-in", Slug = "builtin" },
            new ExternalFeed { Id = 4, SpaceId = 7, FeedType = "BuiltIn", FeedUri = "https://legacy.example.com", Name = "Legacy built-in", Slug = "legacy" });
        await db.SaveChangesAsync();

        var feeds = (await provider.GetResourcesAsync(7)).Where(r => r.Kind == OctopusResourceKind.Feed).ToDictionary(r => r.Id);

        feeds.Keys.ShouldBe([1, 2], ignoreOrder: true);
        feeds[1].IsBuiltIn.ShouldBeTrue();
        feeds[2].IsBuiltIn.ShouldBeFalse();
    }

    [Fact]
    public async Task GetReleaseKeysAsync_ReturnsOnlyTheRequestedProjectsReleasesInTheSpace()
    {
        await using var db = CreateDbContext();
        var provider = new OctopusImportDestinationDataProvider(new EfRepository(db));

        db.Set<Release>().AddRange(
            new Release { Id = 1, SpaceId = 7, ProjectId = 10, ChannelId = 20, Version = "1.0.0" },
            new Release { Id = 2, SpaceId = 7, ProjectId = 10, ChannelId = 21, Version = "1.0.1" },
            new Release { Id = 3, SpaceId = 7, ProjectId = 11, ChannelId = 22, Version = "2.0.0" },
            new Release { Id = 4, SpaceId = 8, ProjectId = 10, ChannelId = 20, Version = "9.9.9" });
        await db.SaveChangesAsync();

        var keys = await provider.GetReleaseKeysAsync(7, [10]);

        keys.ShouldBe([new OctopusImportReleaseKey(10, 20, "1.0.0"), new OctopusImportReleaseKey(10, 21, "1.0.1")], ignoreOrder: true);
        (await provider.GetReleaseKeysAsync(7, [])).ShouldBeEmpty();
    }

    private static SquidDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new SquidDbContext(options);
    }
}
