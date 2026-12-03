using System.Text;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Spaces;
using Squid.Core.Validators.BuiltInPackages;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// Integration tier on the real Postgres schema and the real FileSystem store: the package list's paging and totals, which releases use a version, deleting a
/// version (refused while a release selects it, shared blobs kept), and the retention run and its preview. Its own database, so the other built-in classes and this
/// one never see each other's feeds.
/// </summary>
public class BuiltInRepositoryRetentionIntegrationTests : IntegrationTestBase<BuiltInRepositoryRetentionIntegrationTests>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-retention-{Guid.NewGuid():N}");

    public BuiltInRepositoryRetentionIntegrationTests() : base("BuiltInRetention", "squid_it_builtin_retention")
    {
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // === fixtures ===

    private sealed record Setup(int SpaceId, int FeedId, int StoreId);

    private static byte[] Zip(string content)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("index.html");

            entry.LastWriteTime = new DateTimeOffset(2024, 1, 2, 3, 4, 6, TimeSpan.Zero);

            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

            writer.Write(content);
        }

        return buffer.ToArray();
    }

    private async Task<Setup> SetUpAsync()
    {
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = $"Disk {Guid.NewGuid():N}", Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        return await CreateSpaceAndFeedAsync(store.Id);
    }

    private async Task<Setup> CreateSpaceAndFeedAsync(int storeId)
    {
        var slug = $"s{Guid.NewGuid():N}"[..12];
        var spaceId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var space = new Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;
        });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));

        var feed = await Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(spaceId, CancellationToken.None));

        return new Setup(spaceId, feed.Id, storeId);
    }

    private Task PushAsync(Setup setup, string package, string version, string content = null, int daysOld = 0)
    {
        return PushBytesAsync(setup, package, version, Zip(content ?? $"{package} {version}"), daysOld);
    }

    private async Task PushBytesAsync(Setup setup, string package, string version, byte[] bytes, int daysOld)
    {
        var command = new PushBuiltInPackageCommand { SpaceId = setup.SpaceId, FileName = "package.zip", PackageId = package, Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        await Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));

        if (daysOld > 0)
            await Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE builtin_package SET published_date = now() - make_interval(days => {daysOld}) WHERE feed_id = {setup.FeedId} AND package_id = {package} AND version = {version}"));
    }

    // A version a push would refuse (it does not parse as a version) but an older Squid or an import may have left in the index.
    private Task InsertRowAsync(Setup setup, string package, string version, int daysOld)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new BuiltInPackage { SpaceId = setup.SpaceId, FeedId = setup.FeedId, PackageId = package, Version = version, FileExtension = ".zip", SizeBytes = 7, Sha256 = new string('b', 64), StoreId = setup.StoreId, BlobKey = $"legacy/{package}/{version}.zip", PublishedDate = DateTimeOffset.UtcNow.AddDays(-daysOld), Source = "api" });
            await unitOfWork.SaveChangesAsync();
        });
    }

    private Task<List<BuiltInPackage>> RowsAsync(Setup setup) => Run<IRepository, List<BuiltInPackage>>(r => r.QueryNoTracking<BuiltInPackage>(p => p.FeedId == setup.FeedId).OrderBy(p => p.PackageId).ThenBy(p => p.Id).ToListAsync());

    private async Task<List<string>> VersionsOfAsync(Setup setup, string package) => (await RowsAsync(setup)).Where(r => r.PackageId == package).Select(r => r.Version).OrderBy(v => v).ToList();

    private async Task<int> InsertProjectAsync(int spaceId, string name)
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var project = new Project { Name = name, Slug = $"{name}-{Guid.NewGuid():N}"[..30], IncludedLibraryVariableSetIds = "[]", Json = string.Empty, SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow };

            await repository.InsertAsync(project);
            await unitOfWork.SaveChangesAsync();

            id = project.Id;
        });

        return id;
    }

    private async Task<int> InsertReleaseAsync(int spaceId, int projectId, string version)
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var release = new Release { Version = version, ProjectId = projectId, SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow };

            await repository.InsertAsync(release);
            await unitOfWork.SaveChangesAsync();

            id = release.Id;
        });

        return id;
    }

    private Task SelectAsync(Setup setup, int releaseId, string referenceName, string version)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new ReleaseSelectedPackage { ReleaseId = releaseId, FeedId = setup.FeedId, ActionName = "Deploy", PackageReferenceName = referenceName, Version = version });
            await unitOfWork.SaveChangesAsync();
        });
    }

    private async Task<bool> BlobExistsAsync(BuiltInPackage row)
    {
        var store = await Run<IPackageBlobStoreRegistry, IPackageBlobStore>(r => r.ResolveAsync(row.StoreId, CancellationToken.None));

        return await store.ExistsAsync(row.BlobKey, CancellationToken.None);
    }

    private Task<ListBuiltInPackagesResponseData> ListAsync(Setup setup, string filter = null, int skip = 0, int take = 30)
    {
        return Run<IBuiltInPackageQueryService, ListBuiltInPackagesResponseData>(q => q.ListPackagesAsync(new ListBuiltInPackagesRequest { SpaceId = setup.SpaceId, Filter = filter, Skip = skip, Take = take }, CancellationToken.None));
    }

    private Task<ListBuiltInPackageVersionsResponseData> VersionsAsync(Setup setup, string package)
    {
        return Run<IBuiltInPackageQueryService, ListBuiltInPackageVersionsResponseData>(q => q.ListVersionsAsync(new ListBuiltInPackageVersionsRequest { SpaceId = setup.SpaceId, PackageId = package }, CancellationToken.None));
    }

    private Task DeleteAsync(Setup setup, string package, string version)
    {
        return Run<IBuiltInPackageDeletionService>(d => d.DeleteVersionAsync(new DeleteBuiltInPackageVersionCommand { SpaceId = setup.SpaceId, PackageId = package, Version = version }, CancellationToken.None));
    }

    private Task SetRetentionAsync(Setup setup, bool keepForever, int? days)
    {
        return Run<IBuiltInRetentionService, Squid.Message.Requests.BuiltInPackages.GetBuiltInRepositoryRetentionResponseData>(s => s.SetAsync(new SetBuiltInRepositoryRetentionCommand { SpaceId = setup.SpaceId, KeepForever = keepForever, Days = days }, CancellationToken.None));
    }

    private Task<GetBuiltInRepositoryRetentionResponseData> GetRetentionAsync(Setup setup) => Run<IBuiltInRetentionService, GetBuiltInRepositoryRetentionResponseData>(s => s.GetAsync(setup.SpaceId, CancellationToken.None));

    private Task EnforceAsync() => Run<IBuiltInRetentionService, EnforceBuiltInPackageRetentionResponseData>(s => s.EnforceAllAsync(CancellationToken.None));

    // === package list: paging, total, filter, highest version, size ===

    [Fact]
    public async Task ListPackages_PagesInIdOrder_AndReportsTheTotalAndTheFilteredTotal()
    {
        var setup = await SetUpAsync();

        foreach (var id in new[] { "Pkg.E", "Pkg.A", "Pkg.D", "Other.X", "Pkg.B", "Pkg.C" })
            await PushAsync(setup, id, "1.0.0");

        var second = await ListAsync(setup, skip: 2, take: 2);
        var filtered = await ListAsync(setup, filter: "PKG.", skip: 1, take: 2);
        var beyond = await ListAsync(setup, skip: 50);

        second.TotalCount.ShouldBe(6);
        second.Packages.Select(p => p.PackageId).ShouldBe(["Pkg.B", "Pkg.C"]);
        filtered.TotalCount.ShouldBe(5, "the filter narrows the total too");
        filtered.Packages.Select(p => p.PackageId).ShouldBe(["Pkg.B", "Pkg.C"], "skipped Other.X by the filter, then Pkg.A by the page");
        beyond.Packages.ShouldBeEmpty();
        beyond.TotalCount.ShouldBe(6);
    }

    // The request validator has always accepted a page of up to 500 (ListBuiltInPackagesRequestValidator.MaxTake), and a client that asked for 500 got 500. Such a
    // client predates Skip and TotalCount, so a smaller silent cap would quietly hide packages from it.
    [Fact]
    public async Task ListPackages_ReturnsAPageAsLargeAsTheValidatorAllows_AndKeepsTheDefaultOf30()
    {
        var setup = await SetUpAsync();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var rows = Enumerable.Range(0, 505).Select(i => new BuiltInPackage { SpaceId = setup.SpaceId, FeedId = setup.FeedId, PackageId = $"Bulk.{i:D3}", Version = "1.0.0", FileExtension = ".zip", SizeBytes = 1, Sha256 = new string('a', 64), StoreId = setup.StoreId, BlobKey = $"bulk/{i}.zip", PublishedDate = DateTimeOffset.UtcNow, Source = "api" });

            await repository.InsertAllAsync(rows);
            await unitOfWork.SaveChangesAsync();
        });

        var largest = await ListAsync(setup, take: ListBuiltInPackagesRequestValidator.MaxTake);
        var capped = await ListAsync(setup, take: 5000);
        var defaulted = await Run<IBuiltInPackageQueryService, ListBuiltInPackagesResponseData>(q => q.ListPackagesAsync(new ListBuiltInPackagesRequest { SpaceId = setup.SpaceId }, CancellationToken.None));

        largest.Packages.Count.ShouldBe(500, "a page the validator accepts is returned whole");
        capped.Packages.Count.ShouldBe(500);
        capped.TotalCount.ShouldBe(505);
        defaulted.Packages.Count.ShouldBe(30);
    }

    [Fact]
    public async Task ListPackages_ReportsTheHighestVersionByVersionOrder_AndTheSizeOfAllVersions()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.10.0");
        await PushAsync(setup, "Acme.Web", "1.9.0");
        await InsertRowAsync(setup, "Acme.Web", "nightly", daysOld: 0);
        await InsertRowAsync(setup, "Acme.Api", "alpha", daysOld: 9);
        await InsertRowAsync(setup, "Acme.Api", "beta", daysOld: 2);

        var rows = await RowsAsync(setup);
        var listed = (await ListAsync(setup)).Packages.ToDictionary(p => p.PackageId);

        listed["Acme.Web"].HighestVersion.ShouldBe("1.10.0", "the unparseable 'nightly' ranks below every real version even though it was pushed last");
        listed["Acme.Web"].VersionCount.ShouldBe(3);
        listed["Acme.Web"].TotalSizeBytes.ShouldBe(rows.Where(r => r.PackageId == "Acme.Web").Sum(r => r.SizeBytes));
        listed["Acme.Api"].HighestVersion.ShouldBe("beta", "when nothing parses the newest published wins");
    }

    // === which releases use a version ===

    [Fact]
    public async Task ListVersions_ReportsTheReleasesThatSelectEachVersion_NewestFirst_AtMostFive()
    {
        var setup = await SetUpAsync();
        var project = await InsertProjectAsync(setup.SpaceId, "Web Shop");

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await PushAsync(setup, "Acme.Web", "2.0.0");
        await PushAsync(setup, "Acme.Web", "3.0.0");
        await PushAsync(setup, "Acme.Api", "1.0.0");

        var releases = new List<int>();

        for (var i = 1; i <= 7; i++)
            releases.Add(await InsertReleaseAsync(setup.SpaceId, project, $"0.0.{i}"));

        foreach (var release in releases)
            await SelectAsync(setup, release, "Acme.Web", "1.0.0");

        await SelectAsync(setup, releases[0], "acme.web", "1.0.0");
        await SelectAsync(setup, releases[1], "Acme.Web", "2.0.0");
        await SelectAsync(setup, releases[2], "Acme.Api", "3.0.0");

        var versions = (await VersionsAsync(setup, "Acme.Web")).Versions.ToDictionary(v => v.Version);

        versions["1.0.0"].UsedByReleaseCount.ShouldBe(7, "a release that selects the version twice counts once");
        versions["1.0.0"].UsedBy.Count.ShouldBe(5);
        versions["1.0.0"].UsedBy.Select(u => u.ReleaseId).ShouldBe(releases.AsEnumerable().Reverse().Take(5).ToList(), "newest release first");
        versions["1.0.0"].UsedBy.ShouldAllBe(u => u.ProjectId == project && u.ProjectName == "Web Shop");
        versions["1.0.0"].UsedBy[0].ReleaseVersion.ShouldBe("0.0.7");
        versions["2.0.0"].UsedByReleaseCount.ShouldBe(1);
        versions["3.0.0"].UsedByReleaseCount.ShouldBe(0, "a selection that names another built-in package belongs to that package");
        versions["3.0.0"].UsedBy.ShouldBeEmpty();
    }

    [Fact]
    public async Task ListVersions_UsesTheSamePredicateAsTheGuard_ForEmptyAndVariableReferenceNames()
    {
        var setup = await SetUpAsync();
        var project = await InsertProjectAsync(setup.SpaceId, "App");

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await PushAsync(setup, "Acme.Web", "2.0.0");

        await SelectAsync(setup, await InsertReleaseAsync(setup.SpaceId, project, "1"), "", "1.0.0");
        await SelectAsync(setup, await InsertReleaseAsync(setup.SpaceId, project, "2"), "#{AppPackage}", "2.0.0");

        var versions = (await VersionsAsync(setup, "Acme.Web")).Versions.ToDictionary(v => v.Version);

        versions["1.0.0"].UsedByReleaseCount.ShouldBe(1);
        versions["2.0.0"].UsedByReleaseCount.ShouldBe(1);
    }

    // === delete ===

    [Fact]
    public async Task Delete_OfAnUnusedVersion_RemovesTheRowAndItsFile_AndAuditsIt()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await PushAsync(setup, "Acme.Web", "2.0.0");

        var doomed = (await RowsAsync(setup)).Single(r => r.Version == "1.0.0");

        await DeleteAsync(setup, "acme.web", "1.0.0");

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["2.0.0"]);
        (await BlobExistsAsync(doomed)).ShouldBeFalse();

        var events = await Run<IRepository, List<Event>>(r => r.QueryNoTracking<Event>(e => e.SpaceId == setup.SpaceId && e.Category == EventCategory.DocumentDeleted).ToListAsync());

        events.Count.ShouldBe(1);
        events[0].ReferencesJson.ShouldContain("Acme.Web 1.0.0");
    }

    [Theory]
    [InlineData("Acme.Web")]
    [InlineData("ACME.WEB")]
    [InlineData("")]
    [InlineData("#{AppPackage}")]
    public async Task Delete_OfAVersionAReleaseSelects_IsRefused_AndNothingIsRemoved(string referenceName)
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await SelectAsync(setup, 1, referenceName, "1.0.0");

        var row = (await RowsAsync(setup)).Single();

        await Should.ThrowAsync<PackageVersionInUseException>(() => DeleteAsync(setup, "Acme.Web", "1.0.0"));

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["1.0.0"]);
        (await BlobExistsAsync(row)).ShouldBeTrue();
    }

    [Fact]
    public async Task Delete_OfAVersionThatDoesNotExist_IsNotFound()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0");

        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => DeleteAsync(setup, "Acme.Web", "9.9.9"));
        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => DeleteAsync(setup, "Nope", "1.0.0"));
    }

    [Fact]
    public async Task Delete_KeepsTheFile_WhileAnotherVersionOrPackageSharesIt_AndRemovesItWithTheLast()
    {
        var setup = await SetUpAsync();
        var same = Zip("identical bytes");

        await PushBytesAsync(setup, "Acme.Web", "1.0.0", same, 0);
        await PushBytesAsync(setup, "Acme.Api", "1.0.0", same, 0);

        var rows = await RowsAsync(setup);

        rows.Select(r => r.BlobKey).Distinct().Count().ShouldBe(1, "the same bytes are one blob");

        await DeleteAsync(setup, "Acme.Web", "1.0.0");

        (await BlobExistsAsync(rows[0])).ShouldBeTrue("Acme.Api still points at the file");

        await DeleteAsync(setup, "Acme.Api", "1.0.0");

        (await BlobExistsAsync(rows[0])).ShouldBeFalse();
    }

    // === retention settings ===

    [Fact]
    public async Task Retention_DefaultsToKeepForever_AndSavesAndClearsTheSetting_KeepingTheFeedsStore()
    {
        var setup = await SetUpAsync();

        await Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE external_feed SET properties = {"{\"StoreId\":\"" + setup.StoreId + "\"}"} WHERE id = {setup.FeedId}"));

        var initial = await GetRetentionAsync(setup);

        await SetRetentionAsync(setup, keepForever: false, days: 45);

        var enabled = await GetRetentionAsync(setup);

        await SetRetentionAsync(setup, keepForever: true, days: null);

        var cleared = await GetRetentionAsync(setup);
        var feed = await Run<IBuiltInFeedLocator, ExternalFeed>(l => l.GetAsync(setup.SpaceId, CancellationToken.None));

        initial.KeepForever.ShouldBeTrue();
        initial.Days.ShouldBeNull();
        initial.LastRunDate.ShouldBeNull();
        enabled.KeepForever.ShouldBeFalse();
        enabled.Days.ShouldBe(45);
        cleared.KeepForever.ShouldBeTrue();
        cleared.Days.ShouldBeNull();
        feed.Properties.ShouldContain($"\"StoreId\":\"{setup.StoreId}\"", Case.Sensitive, "the store the feed pushes to survives a retention change");
    }

    [Fact]
    public async Task Retention_ChangesAreAudited_AsAnEditOfTheFeed()
    {
        var setup = await SetUpAsync();

        await SetRetentionAsync(setup, keepForever: false, days: 10);

        var events = await Run<IRepository, List<Event>>(r => r.QueryNoTracking<Event>(e => e.SpaceId == setup.SpaceId && e.Category == EventCategory.DocumentModified).ToListAsync());

        events.ShouldContain(e => e.ReferencesJson.Contains("ExternalFeed"));
    }

    // === retention run ===

    [Fact]
    public async Task Run_WithTheDefaultKeepForever_DeletesNothing()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0", daysOld: 400);
        await PushAsync(setup, "Acme.Web", "2.0.0", daysOld: 400);

        await EnforceAsync();

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["1.0.0", "2.0.0"]);
        (await GetRetentionAsync(setup)).LastRunDate.ShouldBeNull("a feed that keeps forever is not run at all");
    }

    // The highest version is an ephemeral upload whose file went after its deployment (its release keeps the row); the older kept version is the newest one a new
    // release can still deploy, and retention must not take it.
    [Fact]
    public async Task Run_WhenTheHighestVersionsFileWasRemoved_KeepsTheHighestStoredVersion()
    {
        var setup = await SetUpAsync();
        var project = await InsertProjectAsync(setup.SpaceId, "Web Shop");

        await PushAsync(setup, "Acme.Web", "1.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Web", "2.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Web", "3.0.0", daysOld: 100);
        await SelectAsync(setup, await InsertReleaseAsync(setup.SpaceId, project, "9.0.0"), "Acme.Web", "3.0.0");
        await Run<IRepository>(r => r.Database.ExecuteSqlInterpolatedAsync($"UPDATE builtin_package SET delete_after_deploy = true, blob_deleted_date = now() WHERE feed_id = {setup.FeedId} AND version = '3.0.0'"));
        await SetRetentionAsync(setup, keepForever: false, days: 30);

        var preview = await Run<IBuiltInRetentionService, PreviewBuiltInRepositoryRetentionResponseData>(s => s.PreviewAsync(setup.SpaceId, 30, CancellationToken.None));

        await EnforceAsync();

        preview.VersionCount.ShouldBe(1, "only 1.0.0: 3.0.0 is selected and highest, 2.0.0 is the highest version that still holds its file");
        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["2.0.0", "3.0.0"]);
    }

    [Fact]
    public async Task Run_DeletesWhatThePreviewPromised_AndNothingElse()
    {
        var setup = await SetUpAsync();
        var other = await CreateSpaceAndFeedAsync(setup.StoreId);
        var project = await InsertProjectAsync(setup.SpaceId, "Web Shop");

        await PushAsync(setup, "Acme.Web", "1.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Web", "1.1.0", daysOld: 5);
        await PushAsync(setup, "Acme.Web", "2.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Web", "3.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Web", "4.0.0", daysOld: 100);
        await PushAsync(setup, "Acme.Api", "1.0.0", daysOld: 100);
        await PushAsync(other, "Acme.Web", "1.0.0", content: "the other space", daysOld: 100);
        await PushAsync(other, "Acme.Web", "2.0.0", content: "the other space 2", daysOld: 100);
        await SelectAsync(setup, await InsertReleaseAsync(setup.SpaceId, project, "7.0.0"), "Acme.Web", "2.0.0");

        var before = await RowsAsync(setup);
        var expectedBytes = before.Where(r => r.PackageId == "Acme.Web" && r.Version is "1.0.0" or "3.0.0").Sum(r => r.SizeBytes);

        var preview = await Run<IBuiltInRetentionService, PreviewBuiltInRepositoryRetentionResponseData>(s => s.PreviewAsync(setup.SpaceId, 30, CancellationToken.None));

        preview.VersionCount.ShouldBe(2, "1.0.0 and 3.0.0: 1.1.0 is recent, 2.0.0 is selected by a release, 4.0.0 is the highest, Acme.Api's only version is its highest");
        preview.PackageCount.ShouldBe(1);
        preview.SizeBytes.ShouldBe(expectedBytes);
        (await RowsAsync(setup)).Count.ShouldBe(before.Count, "a preview deletes nothing");

        await SetRetentionAsync(setup, keepForever: false, days: 30);
        await EnforceAsync();

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["1.1.0", "2.0.0", "4.0.0"]);
        (await VersionsOfAsync(setup, "Acme.Api")).ShouldBe(["1.0.0"]);
        (await VersionsOfAsync(other, "Acme.Web")).ShouldBe(["1.0.0", "2.0.0"], "another space that keeps forever is untouched");

        var settings = await GetRetentionAsync(setup);

        settings.LastRunDeletedCount.ShouldBe(preview.VersionCount, "the run deletes exactly what the preview counted");
        settings.LastRunDate.ShouldNotBeNull();
        settings.LastRunDate.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1));
        settings.KeepForever.ShouldBeFalse("recording a run does not disturb the settings");
        settings.Days.ShouldBe(30);

        foreach (var survivor in (await RowsAsync(setup)))
            (await BlobExistsAsync(survivor)).ShouldBeTrue();

        foreach (var gone in before.Where(b => b.PackageId == "Acme.Web" && b.Version is "1.0.0" or "3.0.0"))
            (await BlobExistsAsync(gone)).ShouldBeFalse();

        var again = await Run<IBuiltInRetentionService, PreviewBuiltInRepositoryRetentionResponseData>(s => s.PreviewAsync(setup.SpaceId, 30, CancellationToken.None));

        again.VersionCount.ShouldBe(0);
    }

    [Fact]
    public async Task Run_KeepsASharedFile_UntilNoVersionNeedsIt()
    {
        var setup = await SetUpAsync();
        var same = Zip("shared by two packages");

        await PushBytesAsync(setup, "Acme.Web", "1.0.0", same, 100);
        await PushAsync(setup, "Acme.Web", "2.0.0", daysOld: 100);
        await PushBytesAsync(setup, "Acme.Api", "1.0.0", same, 0);

        var shared = (await RowsAsync(setup)).Single(r => r.PackageId == "Acme.Web" && r.Version == "1.0.0");

        await SetRetentionAsync(setup, keepForever: false, days: 30);
        await EnforceAsync();

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBe(["2.0.0"], "Acme.Web 1.0.0 expired");
        (await BlobExistsAsync(shared)).ShouldBeTrue("Acme.Api 1.0.0 still points at the same file");
    }

    // === push and delete of the same file exclude each other ===

    // The lock is taken from another scope, so on another database connection, the way a second request would take it.
    private async Task WhileHoldingTheLockAsync(BuiltInPackage file, Func<Task> whileHeld)
    {
        await Run<IBuiltInBlobLock>(l => l.RunAsync(file.StoreId, file.BlobKey, whileHeld, CancellationToken.None));
    }

    private static async Task<bool> CompletesWithinAsync(Task task, int milliseconds) => await Task.WhenAny(task, Task.Delay(milliseconds)) == task;

    [Fact]
    public async Task Push_ReusingAFile_WaitsForADeleteHoldingItsLock_ThenRewritesTheFileTheDeleteRemoved()
    {
        var setup = await SetUpAsync();
        var same = Zip("shared bytes");

        await PushBytesAsync(setup, "Acme.Web", "1.0.0", same, 0);

        var file = (await RowsAsync(setup)).Single();

        await Run<IBuiltInPackageRemover, bool>(r => r.DeleteIfUnusedAsync(file.Id, CancellationToken.None));

        Task push = null;

        await WhileHoldingTheLockAsync(file, async () =>
        {
            push = PushBytesAsync(setup, "Acme.Api", "1.0.0", same, 0);

            (await CompletesWithinAsync(push, 1500)).ShouldBeFalse("the push must wait while the file is being removed");

            var store = await Run<IPackageBlobStoreRegistry, IPackageBlobStore>(r => r.ResolveAsync(file.StoreId, CancellationToken.None));

            await store.DeleteAsync(file.BlobKey, CancellationToken.None);
        });

        await push;

        var pushed = (await RowsAsync(setup)).Single();

        pushed.BlobKey.ShouldBe(file.BlobKey);
        (await BlobExistsAsync(pushed)).ShouldBeTrue("the push saw the file gone, once it had the lock, and wrote it again");
    }

    [Fact]
    public async Task Delete_WaitsForAPushHoldingTheFilesLock_AndThenKeepsTheFileThePushNowReferences()
    {
        var setup = await SetUpAsync();
        var same = Zip("shared bytes");

        await PushBytesAsync(setup, "Acme.Web", "1.0.0", same, 0);

        var file = (await RowsAsync(setup)).Single();
        Task delete = null;

        await WhileHoldingTheLockAsync(file, async () =>
        {
            delete = DeleteAsync(setup, "Acme.Web", "1.0.0");

            (await CompletesWithinAsync(delete, 1500)).ShouldBeFalse("the delete must wait before it removes a file another push may be reusing");

            await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
            {
                await repository.InsertAsync(new BuiltInPackage { SpaceId = setup.SpaceId, FeedId = setup.FeedId, PackageId = "Acme.Api", Version = "1.0.0", FileExtension = file.FileExtension, SizeBytes = file.SizeBytes, Sha256 = file.Sha256, StoreId = file.StoreId, BlobKey = file.BlobKey, PublishedDate = DateTimeOffset.UtcNow, Source = "api" });
                await unitOfWork.SaveChangesAsync();
            });
        });

        await delete;

        (await VersionsOfAsync(setup, "Acme.Web")).ShouldBeEmpty();
        (await BlobExistsAsync(file)).ShouldBeTrue("the row the push added while it held the lock still needs the file");
    }

    [Fact]
    public async Task APushAndADelete_OfDifferentFiles_DoNotWaitForEachOther()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await PushAsync(setup, "Acme.Api", "1.0.0");

        var web = (await RowsAsync(setup)).Single(r => r.PackageId == "Acme.Web");

        await WhileHoldingTheLockAsync(web, async () =>
        {
            (await CompletesWithinAsync(DeleteAsync(setup, "Acme.Api", "1.0.0"), 5000)).ShouldBeTrue();
        });
    }

    // === summary ===

    [Fact]
    public async Task Summary_AddsUpTheFeed_AndNamesTheStoreItUses()
    {
        var setup = await SetUpAsync();

        await PushAsync(setup, "Acme.Web", "1.0.0");
        await PushAsync(setup, "Acme.Web", "2.0.0");
        await PushAsync(setup, "Acme.Api", "1.0.0");

        var rows = await RowsAsync(setup);
        var summary = await Run<IBuiltInRepositorySummaryService, GetBuiltInRepositorySummaryResponseData>(s => s.GetAsync(setup.SpaceId, CancellationToken.None));
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.GetAsync(setup.StoreId, CancellationToken.None));

        summary.FeedId.ShouldBe(setup.FeedId);
        summary.PackageCount.ShouldBe(2);
        summary.VersionCount.ShouldBe(3);
        summary.TotalSizeBytes.ShouldBe(rows.Sum(r => r.SizeBytes));
        summary.StoreId.ShouldBe(setup.StoreId);
        summary.StoreName.ShouldBe(store.Name);
        summary.StoreLocation.ShouldBe(store.Location);
        summary.StoreWarnings.ShouldBe(store.Warnings);
    }

    [Fact]
    public async Task Summary_OfAnEmptyFeed_IsZeroes()
    {
        var setup = await SetUpAsync();

        var summary = await Run<IBuiltInRepositorySummaryService, GetBuiltInRepositorySummaryResponseData>(s => s.GetAsync(setup.SpaceId, CancellationToken.None));

        summary.PackageCount.ShouldBe(0);
        summary.VersionCount.ShouldBe(0);
        summary.TotalSizeBytes.ShouldBe(0);
    }
}
