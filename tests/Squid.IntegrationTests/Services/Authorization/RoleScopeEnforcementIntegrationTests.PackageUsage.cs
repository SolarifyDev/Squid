using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.PackageStorage;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Requests.BuiltInPackages;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Version 1.0.0 is selected by two releases of project 1 and seven newer ones of project 2, version 2.0.0 by project 2 alone, version 3.0.0 by nothing: the list names and counts the releases of the
/// projects the caller may see, and says of the rest only that the version is in use.
/// </summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    [Theory]
    [InlineData(ProjectAccess.FollowsSpace, Holds.WholeSpace, "9: 2-7 2-6 2-5 2-4 2-3", "1: 2-0", "0:")]
    [InlineData(ProjectAccess.FollowsSpace, Holds.GroupB, "7: 2-7 2-6 2-5 2-4 2-3 and more", "1: 2-0", "0:")]
    [InlineData(ProjectAccess.Private, Holds.WholeSpace, "2: 1-2 1-1 and more", "0: and more", "0:")]
    [InlineData(ProjectAccess.Private, Holds.GroupB, "0: and more", "0: and more", "0:")]
    [InlineData(ProjectAccess.Private, Holds.ProjectTwoInPerson, "7: 2-7 2-6 2-5 2-4 2-3 and more", "1: 2-0", "0:")]
    [InlineData(ProjectAccess.Private, Holds.SpaceOwner, "9: 2-7 2-6 2-5 2-4 2-3", "1: 2-0", "0:")]
    public async Task PackageInUse_NamesAndCountsOnlyTheReleasesTheCallerMaySee(ProjectAccess access, Holds holds, string first, string second, string unused)
    {
        var w = await SeedAsync();
        await PackageUsedByBothProjectsAsync(w);
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);

        var page = await Run<IMediator, BuiltInPackageVersionListResponse>(m => m.RequestAsync<BuiltInPackageVersionListRequest, BuiltInPackageVersionListResponse>(new BuiltInPackageVersionListRequest { SpaceId = 1, PackageId = "Acme.Shared" }), HolderScope);

        page.Data.Items.OrderBy(v => v.Version, StringComparer.Ordinal).Select(Users).ShouldBe([first, second, unused]);
    }

    [Theory]
    [InlineData(ProjectAccess.FollowsSpace, Holds.WholeSpace, 1)]
    [InlineData(ProjectAccess.FollowsSpace, Holds.GroupB, 2)]
    [InlineData(ProjectAccess.Private, Holds.WholeSpace, 2)]
    [InlineData(ProjectAccess.Private, Holds.SpaceOwner, 1)]
    public async Task PackageInUse_NamesCostOneMoreQueryOnlyWhenSomethingMayBeHidden_HoweverManyReleases(ProjectAccess access, Holds holds, int expectedUsageQueries)
    {
        var w = await SeedAsync();
        await PackageUsedByBothProjectsAsync(w);
        await SetAccessAsync(w.Project2, access);
        await GiveAsync(holds, w);

        var few = await QueriesOfVersionListAsync();
        await ReleasesOfSharedPackageAsync(Enumerable.Range(10, 100).SelectMany(i => new[] { (w.Project1, w.Channel1, $"1-{i}", "3.0.0"), (w.Project2, w.Channel2, $"2-{i}", "2.0.0") }));
        var many = await QueriesOfVersionListAsync();

        few.Count(sql => sql.Contains("release_selected_package")).ShouldBe(expectedUsageQueries);
        many.Count.ShouldBe(few.Count, "210 releases ask no more than 10");
    }

    private async Task<List<string>> QueriesOfVersionListAsync()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IMediator>(m => m.RequestAsync<BuiltInPackageVersionListRequest, BuiltInPackageVersionListResponse>(new BuiltInPackageVersionListRequest { SpaceId = 1, PackageId = "Acme.Shared" }), builder => { HolderScope(builder); capture.Registration(connectionString)(builder); });

        return capture.Commands;
    }

    private static string Users(BuiltInPackageVersionDto version) => $"{version.UsedByReleaseCount}: {string.Join(" ", version.UsedBy.Select(u => u.ReleaseVersion).Concat(version.IsUsedOutOfSight ? ["and more"] : []))}".TrimEnd();

    private async Task PackageUsedByBothProjectsAsync(World w)
    {
        await Run<SquidDbContext>(async db =>
        {
            var store = db.Set<PackageStore>().Add(new PackageStore { Name = $"usage-{Guid.NewGuid():N}", Kind = "FileSystem" }).Entity;
            var feed = db.Set<ExternalFeed>().Add(new ExternalFeed { SpaceId = 1, FeedType = BuiltInFeed.FeedType, FeedUri = "", Name = "Built-in feed", Slug = "builtin" }).Entity;
            await db.SaveChangesAsync();

            foreach (var version in new[] { "1.0.0", "2.0.0", "3.0.0" }) db.Add(new BuiltInPackage { SpaceId = 1, FeedId = feed.Id, StoreId = store.Id, PackageId = "Acme.Shared", Version = version, FileExtension = ".zip", SizeBytes = 10, Sha256 = version, ContentFingerprint = version, BlobKey = version, Source = "api" });

            var uses = new[] { (w.Project1, w.Channel1, "1-1", "1.0.0"), (w.Project1, w.Channel1, "1-2", "1.0.0"), (w.Project2, w.Channel2, "2-0", "2.0.0") }.Concat(Enumerable.Range(1, 7).Select(i => (w.Project2, w.Channel2, $"2-{i}", "1.0.0")));

            await db.SaveChangesAsync();
            await ReleasesOfSharedPackageAsync(uses);
        });
    }

    private async Task ReleasesOfSharedPackageAsync(IEnumerable<(int Project, int Channel, string Name, string Version)> uses)
    {
        await Run<SquidDbContext>(async db =>
        {
            var feedId = await db.Set<ExternalFeed>().Where(f => f.SpaceId == 1 && f.FeedType == BuiltInFeed.FeedType).Select(f => f.Id).SingleAsync();

            foreach (var (project, channel, name, version) in uses)
            {
                var release = db.Set<ReleaseEntity>().Add(new ReleaseEntity { SpaceId = 1, ProjectId = project, ChannelId = channel, Version = name }).Entity;
                await db.SaveChangesAsync();

                db.Add(new ReleaseSelectedPackage { ReleaseId = release.Id, FeedId = feedId, ActionName = "Run", PackageReferenceName = "Acme.Shared", Version = version });
            }

            await db.SaveChangesAsync();
        });
    }
}
