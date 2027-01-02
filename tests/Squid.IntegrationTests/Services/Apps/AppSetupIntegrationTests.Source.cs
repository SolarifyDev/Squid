using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Settings.Git;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.BuiltInPackages;
using Squid.UnitTests.Services.Git;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>Runs that fetch what they publish, from a real Git server over HTTPS.</summary>
public partial class AppSetupIntegrationTests
{
    private static Permission[] WhoMayAlsoPush => [.. WhatAPublisherHolds, Permission.FeedEdit];

    private async Task WithRepositoryAsync(Func<GitHttpsServer, TestRepository, Task> test)
    {
        var existingDirs = Directory.GetDirectories(_gitServer.Root).ToHashSet(StringComparer.Ordinal);

        try
        {
            await test(_gitServer, _gitServer.Create("shop", ("web/index.html", "one"), ("web/.env", "PASSWORD=hunter2"), ("elsewhere.txt", "x")));
        }
        finally
        {
            foreach (var dir in Directory.GetDirectories(_gitServer.Root))
            {
                if (!existingDirs.Contains(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
        }
    }

    private Task<AppSetupDto> StartFromAsync(World world, Person person, string address, int? projectId = null, string packageId = null) =>
        StartAsync(world, person, c => (c.PackageId, c.Version, c.SourceAddress, c.ProjectId, c.MachineId) = (packageId, null, address, projectId, projectId == null ? world.MachineId : null));

    private Task<List<BuiltInPackage>> VersionsAsync(string packageId) => ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == packageId).OrderBy(p => p.Id).ToListAsync());

    private static string PageOf(GitHttpsServer server, string folder = "web") => $"{server.Url}/shop/-/tree/main/{folder}";

    [Fact]
    public Task ARepositoryIsFetched_StoredAndPublished_WithWhereItCameFrom() => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);
        var run = await StartFromAsync(world, person, PageOf(server).Replace("https://", "https://amy:hunter2@") + "?token=hunter2");

        (run.PackageId, run.Version, run.Step, run.Source.Address, run.Source.Commit).ShouldBe(("shop", null, AppSetupStep.Fetch, PageOf(server), null));
        run.Items.Select(i => i.Code).ShouldBe(["fetch", "prepare", "deploy"]);

        await RunQueuedAsync();

        var commit = repository.Git("rev-parse", "HEAD");
        var waiting = await StateAsync(run.Id);
        var version = (await VersionsAsync("shop")).Single();
        var source = AppSetupProjection.Describe(waiting).Source;

        (waiting.Run.Status, waiting.Run.Step, waiting.Run.Version).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify, version.Version), $"{waiting.Run.ResultCode} {waiting.Run.ResultDetail}");
        (source.Reference, source.Folder, source.Commit, source.LeftOutCount).ShouldBe(("main", "web", commit, 1));
        source.LeftOut.ShouldBe([".env"]);
        PackageOrigins.Read(version.Origin, version.Sha256).ShouldBe(new PackageOrigin { Kind = "git", Repository = $"{server.Url}/shop.git", Reference = "main", Folder = "web", Commit = commit, Sha256 = version.Sha256 });
        version.PublishedBy.ShouldBe(person.UserId);
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
        (await ReadAsync(r => r.Database.SqlQuery<string>($"SELECT app_setup_run::text AS \"Value\" FROM app_setup_run").SingleAsync())).ShouldNotContain("hunter2");
    });

    // What it fetched is a known file, so its approval covers a second publish of that file. What the repository holds by then does not matter.
    [Fact]
    public Task ARepositoryWhoseAppListensOnAnotherPort_IsPublishedAgain_WithoutFetchingAgain() => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);
        var repository = server.Create("api", ("Dockerfile", "FROM scratch\nEXPOSE 8080"));
        var run = await StartFromAsync(world, person, $"{server.Url}/api");
        await RunQueuedAsync();

        var first = await StateAsync(run.Id);
        repository.Commit("Another port", ("Dockerfile", "FROM scratch\nEXPOSE 9090"));
        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(run.Id);
        var version = (await VersionsAsync("api")).ShouldHaveSingleItem();
        (second.Run.Status, second.Attempt.Number, second.Run.ContainerPort).ShouldBe((AppSetupStatus.Waiting, 2, 3000), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (second.Run.Version, second.Run.PackageSha256, second.Run.Source).ShouldBe((version.Version, version.Sha256, first.Run.Source));
        (await MadeAsync()).ShouldBe(new Made(1, 1, 2, 2));
    });

    // Every point at which a server can be killed, the ones of the fetch and those after it.
    [Theory]
    [InlineData("taken")]
    [InlineData("source stored")]
    [InlineData("source kept")]
    [InlineData("before the publish is counted")]
    [InlineData("release made")]
    [InlineData("deployment stored")]
    public Task AServerThatStopsWhileFetching_LeavesOneVersion_AndOnePublish(string at) => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server));

        await RunQueuedUntilTheServerStopsAsync(at);
        await AnotherServerGoesOnAsync();

        var waiting = await StateAsync(run.Id);
        (waiting.Run.Status, waiting.Run.Step).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify), $"{at}: {waiting.Run.ResultCode} {waiting.Run.ResultDetail}");
        (await VersionsAsync("shop")).Count.ShouldBe(1);
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1), at);
    });

    // Whoever may change the app may give it a new version, and not the other packages of the space.
    [Fact]
    public Task ANewVersion_NeedsNoRightToTheSpacesPackages_AndUsesTheAppsOwn() => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        var app = await PublishDirectlyAsync(world, world.Owner, "1.0.2");
        var run = await StartFromAsync(world, world.Owner, PageOf(server), app.ProjectId);

        run.PackageId.ShouldBe(PackageId);
        await RunQueuedAsync();

        var waiting = await StateAsync(run.Id);
        var stored = (await VersionsAsync(PackageId))[^1];
        waiting.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{waiting.Run.ResultCode} {waiting.Run.ResultDetail}");
        (waiting.Run.Version, PackageOrigins.Read(stored.Origin, stored.Sha256).Commit).ShouldBe((stored.Version, repository.Git("rev-parse", "HEAD")));
        (await VersionsAsync("shop")).ShouldBeEmpty();
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ANewApp_NeedsTheRightToTheSpacesPackages_WhenItStartsAndWhenItIsStored(bool isLostMeanwhile) => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();

        if (!isLostMeanwhile)
        {
            (await Should.ThrowAsync<PermissionDeniedException>(() => StartFromAsync(world, world.Owner, PageOf(server)))).Permission.ShouldBe(Permission.FeedEdit);
            (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>().CountAsync())).ShouldBe(0);
            return;
        }

        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server));

        await SqlAsync($"DELETE FROM user_role_permission WHERE permission = 'FeedEdit'");
        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.ResultCode.ShouldBe(AppSetupResultCodes.AccessLost);
        (await VersionsAsync("shop")).ShouldBeEmpty();
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    });

    // A version stored in another app's package would be offered to that app.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ANewApp_NeverStoresIntoAnotherAppsPackage(bool isMadeMeanwhile) => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);

        if (!isMadeMeanwhile)
        {
            await PublishDirectlyAsync(world, world.Owner, "1.0.0");
            await Should.ThrowAsync<AppAlreadyExistsException>(() => StartFromAsync(world, person, PageOf(server), packageId: PackageId.ToUpperInvariant()));
            return;
        }

        var run = await StartFromAsync(world, person, PageOf(server), packageId: PackageId);

        await PublishDirectlyAsync(world, world.Owner, "1.0.0");
        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.ResultCode.ShouldBe(AppSetupResultCodes.Refused);
        (await VersionsAsync(PackageId)).Count.ShouldBe(3, "only the ones that were there");
    });

    // Nobody can have looked at the files before Squid fetched them, so the question about its scripts comes at the end of the first run.
    [Fact]
    public Task ARepositoryWithPackageScripts_IsPublishedOnlyOnceSomebodyAgreedToLeaveThemOut() => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);

        repository.Commit("scripts", ("web/PreDeploy.sh", "echo hi"));

        var asked = await StartFromAsync(world, person, PageOf(server));
        await RunQueuedAsync();

        var over = (await StateAsync(asked.Id)).Run;
        (over.Status, over.ResultCode, over.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.PackageScriptsNotRun, "PreDeploy.sh"));
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));

        var agreed = await StartAsync(world, person, c => (c.PackageId, c.Version, c.SourceAddress, c.WithoutPackageScripts) = (null, null, PageOf(server), true));
        await RunQueuedAsync();

        var waiting = (await StateAsync(agreed.Id)).Run;
        waiting.Status.ShouldBe(AppSetupStatus.Waiting, $"{waiting.ResultCode} {waiting.ResultDetail}");
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
        (await VersionsAsync("shop")).ShouldHaveSingleItem("starting again makes no second version");
        (await VersionsAsync("shop-2")).ShouldBeEmpty("and no second package");
    });

    // A build reads what it makes public from these files, and none of them is taken from a repository. So there is nothing to confirm, and nothing private that a build could show.
    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".env.production")]
    [InlineData(".env.production.local")]
    public Task AValueThatLooksPrivate_NeverLeavesTheRepository(string file) => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        repository.Commit("site", ("site/package.json", """{"name":"shop","scripts":{"build":"vite build"},"devDependencies":{"vite":"^7.0.0"}}"""), ("site/package-lock.json", """{"name":"shop","lockfileVersion":3,"packages":{}}"""), ("site/index.html", "one"), ($"site/{file}", $"{PrivateName}={PrivateValue}\n"));

        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server, "site"));
        await RunQueuedAsync();

        var stored = await ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == "shop").SingleAsync());
        var waiting = (await StateAsync(run.Id)).Run;

        waiting.Status.ShouldBe(AppSetupStatus.Waiting, waiting.ResultDetail);
        AppSetupSources.Read(waiting.Source).LeftOut.ShouldBe([file]);
        stored.PublicValues.ShouldNotBeNull();
        stored.PublicValues.ShouldNotContain(PrivateName);
    });

    // ── A name nobody chose ───────────────────────────────

    // A Deploy project that uses such a package could take the newest version of it for its next release.
    [Theory]
    [InlineData("an uploaded package")]
    [InlineData("an app that was uploaded")]
    [InlineData("a repository of the same name")]
    [InlineData("another folder of the repository")]
    [InlineData("another branch of the repository")]
    [InlineData("an app without a version")]
    public Task APackageOfSomethingElse_GetsNoVersion_WhenNobodyNamedOne(string there) => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);

        await TakeShopAsync(there, world, person, server, repository);

        await SqlAsync($"UPDATE app_setup_run SET status = 'Succeeded', finished_date = now()");

        var before = await VersionsOfAnyCaseAsync("shop");
        var run = await StartAsync(world, person, c => (c.Name, c.PackageId, c.Version, c.SourceAddress) = ("Second shop", null, null, PageOf(server)));
        await RunQueuedAsync();

        run.PackageId.ShouldBe("shop-2");
        run.Source.PackageNamedBySquid.ShouldBeTrue();
        var waiting = (await StateAsync(run.Id)).Run;
        waiting.Status.ShouldBe(AppSetupStatus.Waiting, $"{waiting.ResultCode} {waiting.ResultDetail}");
        (await VersionsAsync("shop-2")).Count.ShouldBe(1);
        (await VersionsOfAnyCaseAsync("shop")).ShouldBe(before);
    });

    private async Task TakeShopAsync(string there, World world, Person person, GitHttpsServer server, TestRepository repository)
    {
        switch (there)
        {
            case "an uploaded package":
                await PushAsync(world.SpaceId, "1.0.0", "Shop");
                break;
            case "an app that was uploaded":
            case "an app without a version":
                await PushAsync(world.SpaceId, "1.0.0", "Shop");
                await StartAsync(world, person, c => c.PackageId = "Shop");
                await RunQueuedAsync();
                if (there == "an app without a version") await SqlAsync($"DELETE FROM builtin_package WHERE package_id = 'Shop'");
                break;
            case "a repository of the same name":
                server.Create("other/shop", ("web/index.html", "other"));
                await StartFromAsync(world, person, $"{server.Url}/other/shop/-/tree/main/web");
                await RunQueuedAsync();
                break;
            case "another branch of the repository":
                repository.Git("branch", "next");
                await StartFromAsync(world, person, PageOf(server).Replace("/main/", "/next/"));
                await RunQueuedAsync();
                break;
            default:
                repository.Commit("api", ("api/index.html", "api"));
                await StartFromAsync(world, person, PageOf(server, "api"));
                await RunQueuedAsync();
                break;
        }
    }

    private Task<List<int>> VersionsOfAnyCaseAsync(string packageId) => ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId.ToLower() == packageId).OrderBy(p => p.Id).Select(p => p.Id).ToListAsync());

    [Theory]
    [InlineData("/shop/-/tree/main/web", "/shop/-/tree/main/web")]
    [InlineData("/site", "/site")]
    [InlineData("/site", "/site/-/tree/main")]
    [InlineData("/site/-/tree/main", "/site.git")]
    public Task TheAppOfTheSameFolder_IsToldOf_AndNotMadeTwice(string first, string second) => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);
        server.Create("site", ("index.html", "one"));
        await StartFromAsync(world, person, server.Url + first);
        await RunQueuedAsync();
        await SqlAsync($"UPDATE app_setup_run SET status = 'Succeeded', finished_date = now()");

        await Should.ThrowAsync<AppAlreadyExistsException>(() => StartFromAsync(world, person, server.Url + second));
    });

    [Fact]
    public Task APackageThePersonNamed_StaysTheirChoice() => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, "1.0.0", "shop");
        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server), packageId: "shop");
        await RunQueuedAsync();

        (run.PackageId, run.Source.PackageNamedBySquid, (await VersionsAsync("shop")).Count).ShouldBe(("shop", false, 2));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TwoStartsAtTheSameMoment_ShareNoPackage(bool sameFolder) => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();
        var people = new[] { await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), await AddPersonAsync(world.SpaceId, WhoMayAlsoPush) };
        repository.Commit("api", ("api/index.html", "api"));

        var refusals = await Task.WhenAll(people.Select(async (person, i) => await Record.ExceptionAsync(() => StartFromAsync(world, person, PageOf(server, sameFolder || i == 0 ? "web" : "api")))));
        var packages = await ReadAsync(r => r.QueryNoTracking<AppSetupRun>().Select(x => x.PackageId).OrderBy(id => id).ToListAsync());

        packages.ShouldBe(sameFolder ? ["shop"] : ["shop", "shop-2"]);
        refusals.Where(ex => ex != null).Select(ex => ex.GetType()).ShouldBe(sameFolder ? [typeof(AppSetupInProgressException)] : []);
    });

    // The package was free when the run was started.
    [Fact]
    public Task ANameThatIsTakenWhileTheRepositoryIsRead_GetsNoVersion() => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server));
        await PushAsync(world.SpaceId, "1.0.0", "Shop");
        await RunQueuedAsync();

        var over = (await StateAsync(run.Id)).Run;
        (over.Status, over.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Refused));
        over.ResultDetail.ShouldContain("Start again");
        (await VersionsOfAnyCaseAsync("shop")).Count.ShouldBe(1);
    });

    // Whoever may change the app but not the space's packages has no other way to remove a version that could not be published.
    [Fact]
    public Task AVersionFetchedForAnApp_CanBeTakenBack() => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var app = await PublishDirectlyAsync(world, world.Owner, "1.0.2");
        var run = await StartFromAsync(world, world.Owner, PageOf(server), app.ProjectId);
        Server.Meanwhile = ("source kept", _ => CancelAsync(world, run.Id));
        await RunQueuedAsync();

        var over = (await StateAsync(run.Id)).Run;
        over.Status.ShouldBe(AppSetupStatus.Cancelled);
        (await VersionsAsync(PackageId)).ShouldContain(v => v.Version == over.Version);

        var deleted = await AsAsync(world.Owner, mediator => mediator.SendAsync<DeleteAppVersionCommand, DeleteAppVersionResponse>(new DeleteAppVersionCommand { SpaceId = world.SpaceId, ProjectId = app.ProjectId, Version = over.Version }));

        deleted.Data.Deleted.ShouldBeTrue();
        (await VersionsAsync(PackageId)).ShouldNotContain(v => v.Version == over.Version);
    });

    [Fact]
    public async Task AllSpacesTogether_ReadNoMoreRepositoriesThanTheLimit()
    {
        var world = await SetUpAsync();
        var spaces = new[] { world.SpaceId, await AddOtherSpaceAsync() };

        await Run<IAppSetupStore>(async store =>
        {
            Task<int?> AddRunAsync(int spaceId, int i, string source) => store.AddAsync(new AppSetupRun { SpaceId = spaceId, UserId = world.Owner.UserId, PackageId = $"package-{i}", Version = source == null ? "1.0.0" : null, Source = source }, new AppSetupExtras(null, []), new AppSetupLimits(100, 100, 100, 100, 2), CancellationToken.None);

            const string source = """{"address":"https://github.com/acme/shop"}""";

            (await AddRunAsync(spaces[0], 1, source)).ShouldNotBeNull();
            (await AddRunAsync(spaces[1], 2, source)).ShouldNotBeNull();
            (await Should.ThrowAsync<AppSetupFetchLimitReachedException>(() => AddRunAsync(spaces[0], 3, source))).Message.ShouldBe("Squid is already reading 2 repositories. Try again soon.");
            (await AddRunAsync(spaces[0], 4, null)).ShouldNotBeNull("an uploaded package reads none");
        });
    }

    [Theory]
    [InlineData("missing", "The folder was not found in the repository.")]
    [InlineData("secrets", "There is nothing to publish at this address: every file there looks like it holds a secret or is a link that leads out of the folder (.env, .npmrc).")]
    public Task WhatCannotBePublished_EndsTheRunWithTheReason(string folder, string expected) => WithRepositoryAsync(async (server, repository) =>
    {
        var world = await SetUpAsync();

        repository.Commit("secrets", ("secrets/.env", "x"), ("secrets/.npmrc", "x"));

        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server, folder));

        await RunQueuedAsync();

        var over = (await StateAsync(run.Id)).Run;
        (over.Status, over.ResultCode, over.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.SourceUnusable, expected));
        (await VersionsAsync("shop")).ShouldBeEmpty();
    });

    // Whoever may publish an app may not look into the server's network with it.
    [Fact]
    public Task AnAddressInsideTheNetwork_IsRefused_UnlessAnAdministratorTrustsItsHost() => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var trusted = CurrentScope.Resolve<GitSourceSetting>().TrustedHosts;
        var run = await StartFromAsync(world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush), PageOf(server));

        trusted.Clear();

        try
        {
            await RunQueuedAsync();
        }
        finally
        {
            trusted.Add("localhost");
        }

        (await StateAsync(run.Id)).Run.ResultDetail.ShouldBe("Squid found no public address for localhost. If it is inside your network, an administrator can list it in GitSource:TrustedHosts.");
    });

    [Theory]
    [InlineData(null)]
    [InlineData("source stored")]
    public Task ARunCancelledBeforeItHasFetched_PublishesNothing(string at) => WithRepositoryAsync(async (server, _) =>
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);
        var run = await StartFromAsync(world, person, PageOf(server));

        if (at == null) await CancelAsync(world, run.Id, person);
        else Server.Meanwhile = (at, _ => CancelAsync(world, run.Id, person));

        await RunQueuedAsync();

        var over = (await StateAsync(run.Id)).Run;
        (over.Status, over.Version).ShouldBe((AppSetupStatus.Cancelled, null));
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyFetchesAtOnce_NeverPassTheirLimit_AndLeaveTheOtherRunsAlone(bool ofOnePerson)
    {
        var world = await SetUpAsync();
        var limits = ofOnePerson ? new AppSetupLimits(100, 100, 2, 100, 100) : new AppSetupLimits(100, 100, 100, 2, 100);
        var people = ofOnePerson ? [world.Owner] : new[] { world.Owner, await AddPersonAsync(world.SpaceId) };

        await Run<IAppSetupStore>(async store =>
        {
            Task<int?> AddRunAsync(int i, string source) => store.AddAsync(new AppSetupRun { SpaceId = world.SpaceId, UserId = people[i % people.Length].UserId, PackageId = $"package-{i}", Version = source == null ? "1.0.0" : null, Source = source }, new AppSetupExtras(null, []), limits, CancellationToken.None);

            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i => await Record.ExceptionAsync(() => AddRunAsync(i, """{"address":"https://github.com/acme/shop"}"""))));

            results.Count(ex => ex == null).ShouldBe(2);
            results.Where(ex => ex != null).ShouldAllBe(ex => ex is AppSetupFetchLimitReachedException);
            (await AddRunAsync(20, null)).ShouldNotBeNull();
        });
    }
}
