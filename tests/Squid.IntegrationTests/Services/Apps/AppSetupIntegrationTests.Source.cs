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
        var server = new GitHttpsServer();

        await server.InitializeAsync();

        try
        {
            await test(server, server.Create("shop", ("web/index.html", "one"), ("web/.env", "PASSWORD=hunter2"), ("elsewhere.txt", "x")));
        }
        finally
        {
            await server.DisposeAsync();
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
    });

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
        var limits = ofOnePerson ? new AppSetupLimits(100, 100, 2, 100) : new AppSetupLimits(100, 100, 100, 2);
        var people = ofOnePerson ? [world.Owner] : new[] { world.Owner, await AddPersonAsync(world.SpaceId) };

        await Run<IAppSetupStore>(async store =>
        {
            Task<int?> AddRunAsync(int i, string source) => store.AddAsync(new AppSetupRun { SpaceId = world.SpaceId, UserId = people[i % people.Length].UserId, PackageId = $"package-{i}", Version = source == null ? "1.0.0" : null, Source = source }, null, limits, CancellationToken.None);

            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i => await Record.ExceptionAsync(() => AddRunAsync(i, """{"address":"https://github.com/acme/shop"}"""))));

            results.Count(ex => ex == null).ShouldBe(2);
            results.Where(ex => ex != null).ShouldAllBe(ex => ex is AppSetupFetchLimitReachedException);
            (await AddRunAsync(20, null)).ShouldNotBeNull();
        });
    }
}
