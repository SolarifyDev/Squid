using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Rewrap;
using Squid.Core.Settings.Security;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.UnitTests.Services.Git;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>Private repositories, on a real Git server that demands a token: given once, kept for one app and one repository, and never anywhere to be read.</summary>
public partial class AppSetupIntegrationTests
{
    private const string OtherToken = "another-test-token";

    private sealed record Private(GitHttpsServer Server, TestRepository Repository, World World, Person Person)
    {
        public string Address => $"{Server.Url}/private/shop/-/tree/main/web";
    }

    private Task WithPrivateRepositoryAsync(Func<Private, Task> test) => WithRepositoryAsync(async (server, _) =>
    {
        var repository = server.Create("private/shop", ("web/index.html", "one"));
        var world = await SetUpAsync();

        await test(new Private(server, repository, world, await AddPersonAsync(world.SpaceId, WhoMayAlsoPush)));
    });

    private async Task<AppSetupRun> PublishFromAsync(Private p, string token = null, int? projectId = null, string address = null, Person person = null, string user = null)
    {
        var run = await StartAsync(p.World, person ?? p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken, c.AccessTokenUser, c.ProjectId, c.MachineId) = (null, null, address ?? p.Address, token, user, projectId, projectId == null ? p.World.MachineId : null));

        await RunQueuedAsync();

        return (await StateAsync(run.Id)).Run;
    }

    private async Task<int> PublishedAsync(Private p, string token = GitHttpsServer.Token)
    {
        var run = await PublishFromAsync(p, token);

        run.Status.ShouldBe(AppSetupStatus.Waiting, $"{run.ResultCode} {run.ResultDetail}");
        await EndRunsAsync();

        return run.ProjectId.Value;
    }

    private Task EndRunsAsync() => SqlAsync($"UPDATE app_setup_run SET status = 'Succeeded', finished_date = now() WHERE finished_date IS NULL");

    private Task<List<AppSource>> SourcesAsync() => ReadAsync(r => r.QueryNoTracking<AppSource>().ToListAsync());

    private async Task<string> TokenOfAsync(AppSource source) => source.ProtectedAccessToken == null ? null : await Run<IAtRestSecretProtector, string>(p => p.UnprotectAsync(source.ProtectedAccessToken, AppSourceTokens.Context));

    private Task<string> TokenWithRunAsync(int runId) => Run<SquidDbContext, string>(db => db.Database.SqlQuery<string>($"SELECT protected_access_token AS \"Value\" FROM app_setup_run WHERE id = {runId}").SingleAsync());

    private Task RemoveTokenAsync(Private p, int projectId, Person person = null) => AsAsync(person ?? p.Person, m => m.SendAsync<RemoveAppAccessTokenCommand, RemoveAppAccessTokenResponse>(new RemoveAppAccessTokenCommand { SpaceId = p.World.SpaceId, ProjectId = projectId }));

    private Task<AppSourceDto> ShownSourceAsync(int projectId) => Run<IAppSourceService, AppSourceDto>(s => s.FindAsync(projectId, CancellationToken.None));

    private Task<string> NameOfAsync(Person person) => Run<SquidDbContext, string>(db => db.Database.SqlQuery<string>($"SELECT COALESCE(NULLIF(display_name, ''), user_name) AS \"Value\" FROM user_account WHERE id = {person.UserId}").SingleAsync());

    // Every column of every table, so that a place nobody thought of is found too.
    private Task<List<string>> TablesThatHoldAsync(string text) => Run<SquidDbContext, List<string>>(async db =>
    {
        var tables = await db.Database.SqlQuery<string>($"SELECT table_name::text AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE'").ToListAsync();
        var found = new List<string>();

        foreach (var table in tables)
        {
            if (await db.Database.SqlQueryRaw<int>($"SELECT count(*)::int AS \"Value\" FROM \"{table}\" t WHERE position({{0}} in t::text) > 0", text).SingleAsync() > 0) found.Add(table);
        }

        return found;
    });

    [Fact]
    public Task ATokenIsGivenOnce_AndTheNextVersionNeedsNone() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);

        var source = (await SourcesAsync()).ShouldHaveSingleItem();
        (source.ProjectId, source.PackageId, source.Address, source.Repository, source.UserId).ShouldBe((projectId, "shop", p.Address, $"{p.Server.Url}/private/shop", p.Person.UserId));
        (await TokenOfAsync(source)).ShouldContain(GitHttpsServer.Token);

        p.Repository.Commit("two", ("web/index.html", "two"));
        var colleague = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds);
        var next = await PublishFromAsync(p, projectId: projectId, person: colleague);

        next.Status.ShouldBe(AppSetupStatus.Waiting, $"{next.ResultCode} {next.ResultDetail}");
        AppSetupSources.Read(next.Source).Commit.ShouldBe(p.Repository.Git("rev-parse", "HEAD"));
        (await VersionsAsync("shop")).Count.ShouldBe(2);
        source = (await SourcesAsync()).ShouldHaveSingleItem();
        source.UserId.ShouldBe(p.Person.UserId, "whoever gave the token");
        (await TokenOfAsync(source)).ShouldContain(GitHttpsServer.Token, customMessage: "it is there for the version after that, too");
    });

    // Two values of the run that stand side by side in its INSERT.
    [Fact]
    public Task ATokenAndTheParts_AreBothKept() => WithPrivateRepositoryAsync(async p =>
    {
        p.Repository.Commit("an app of parts", ("web/Dockerfile", "FROM busybox\nEXPOSE 8080\n"));

        var run = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken, c.Parts) = (null, null, p.Address, GitHttpsServer.Token, [Api(), Worker]));

        (await TokenWithRunAsync(run.Id)).ShouldStartWith("SQUID_ENCRYPTED");
        AppSetupProjection.Describe(await StateAsync(run.Id)).Parts.ShouldBe([Api(), Worker]);

        await RunQueuedAsync();

        var published = await StateAsync(run.Id);
        published.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{published.Run.ResultCode} {published.Run.ResultDetail}");
        (await AppOfAsync(p.World, published.Run.ProjectId.Value)).Parts.ShouldBe([Api(), Worker]);
        (await TokenOfAsync((await SourcesAsync()).ShouldHaveSingleItem())).ShouldContain(GitHttpsServer.Token);
    });

    [Fact]
    public Task TheToken_IsNowhereToBeRead() => WithPrivateRepositoryAsync(async p =>
    {
        var run = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken) = (null, null, p.Address, $" {GitHttpsServer.Token}\n"));

        (await TokenWithRunAsync(run.Id)).ShouldStartWith("SQUID_ENCRYPTED");
        await RunQueuedAsync();
        (await TokenWithRunAsync(run.Id)).ShouldBeNull("the app has it now");
        await EndRunsAsync();

        var projectId = (await StateAsync(run.Id)).Run.ProjectId.Value;
        await PublishFromAsync(p, OtherToken, projectId);
        await PublishFromAsync(p, projectId: projectId);

        foreach (var token in new[] { GitHttpsServer.Token, OtherToken, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(p.Server.Accepts)) })
        {
            (await TablesThatHoldAsync(token)).ShouldBeEmpty();
            foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) System.Text.Encoding.Latin1.GetString(await File.ReadAllBytesAsync(file)).ShouldNotContain(token);
            System.Text.Json.JsonSerializer.Serialize(await ShownSourceAsync(projectId)).ShouldNotContain(token);
            System.Text.Json.JsonSerializer.Serialize(await ShownAsync(run.Id)).ShouldNotContain(token);
        }

        (await TablesThatHoldAsync("/private/shop")).ShouldContain("app_source", "the search does find what is there");
    });

    // ── Refused ───────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WithoutATokenThatWorks_ThePersonIsToldWhichFieldHelps(bool hidesPrivate) => WithPrivateRepositoryAsync(async p =>
    {
        p.Server.HidesPrivate = hidesPrivate;

        var none = await PublishFromAsync(p);
        var wrong = await PublishFromAsync(p, OtherToken);

        (none.Status, none.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.SourceNeedsToken));
        (wrong.Status, wrong.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.SourceTokenRefused));
        AppSetupProjection.Describe(await StateAsync(wrong.Id)).Help.Fields.ShouldBe(["accessToken", "sourceAddress"]);
        (await TokenWithRunAsync(wrong.Id)).ShouldBeNull();
        (await SourcesAsync()).ShouldBeEmpty("a token that was refused is not kept");
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    });

    [Fact]
    public Task ATokenThatExpired_IsMarked_AndReplacedByOneThatWorks() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        p.Server.Accepts = $"oauth2:{OtherToken}";

        (await PublishFromAsync(p, projectId: projectId)).ResultCode.ShouldBe(AppSetupResultCodes.SourceTokenRefused);
        (await ShownSourceAsync(projectId)).AccessTokenRefusedDate.ShouldNotBeNull();

        (await PublishFromAsync(p, "a-mistyped-token", projectId)).ResultCode.ShouldBe(AppSetupResultCodes.SourceTokenRefused);
        (await TokenOfAsync((await SourcesAsync()).Single())).ShouldContain(GitHttpsServer.Token, customMessage: "one that does not work replaces nothing");

        (await PublishFromAsync(p, OtherToken, projectId)).Status.ShouldBe(AppSetupStatus.Waiting);
        (await TokenOfAsync((await SourcesAsync()).Single())).ShouldContain(OtherToken);
        (await ShownSourceAsync(projectId)).AccessTokenRefusedDate.ShouldBeNull();
    });

    [Fact]
    public Task ATokenThatCannotBeRead_IsAskedForAgain() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await SqlAsync($"UPDATE app_source SET protected_access_token = 'SQUID_ENCRYPTED_V2:AAAA'");

        var run = await PublishFromAsync(p, projectId: projectId);

        (run.ResultCode, run.ResultDetail).ShouldBe((AppSetupResultCodes.SourceTokenRefused, "Squid can no longer read the access token it kept for this repository. Give it again."));
    });

    [Fact]
    public Task ATokenWithAUserNameOfItsOwn_IsUsedWithIt() => WithPrivateRepositoryAsync(async p =>
    {
        p.Server.Accepts = $"deploy-1:{GitHttpsServer.Token}";

        (await PublishFromAsync(p, GitHttpsServer.Token)).ResultCode.ShouldBe(AppSetupResultCodes.SourceTokenRefused);
        (await PublishFromAsync(p, GitHttpsServer.Token, user: "deploy-1")).Status.ShouldBe(AppSetupStatus.Waiting);
    });

    // ── Before there is an app ────────────────────────────

    [Theory]
    [InlineData("a wrong folder")]
    [InlineData("a wrong branch")]
    [InlineData("a question")]
    public Task AFirstTryThatStops_DoesNotAskForTheTokenAgain(string by) => WithPrivateRepositoryAsync(async p =>
    {
        if (by == "a question") p.Repository.Commit("scripts", ("web/PreDeploy.sh", "echo hi"));

        var address = by switch { "a wrong folder" => p.Address + "x", "a wrong branch" => p.Address.Replace("/main/", "/mian/"), _ => p.Address };
        var first = await PublishFromAsync(p, GitHttpsServer.Token, address: address);
        first.Status.ShouldBe(AppSetupStatus.Failed);
        (await SourcesAsync()).ShouldHaveSingleItem().ProjectId.ShouldBeNull();
        (await TokenWithRunAsync(first.Id)).ShouldBeNull();

        var stranger = await AddPersonAsync(p.World.SpaceId, WhoMayAlsoPush);
        (await PublishFromAsync(p, person: stranger)).ResultCode.ShouldBe(AppSetupResultCodes.SourceNeedsToken, "until there is an app it is only for the person who gave it");

        var again = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.WithoutPackageScripts) = (null, null, p.Address, true));
        await RunQueuedAsync();

        var run = (await StateAsync(again.Id)).Run;
        run.Status.ShouldBe(AppSetupStatus.Waiting, $"{run.ResultCode} {run.ResultDetail}");
        (await SourcesAsync()).ShouldHaveSingleItem().ProjectId.ShouldBe(run.ProjectId);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TwoPeopleWithOneNewName_EachHaveTheirOwnToken_AndThatOfWhoeverPublishesIsTheApps(bool firstPublishes) => WithPrivateRepositoryAsync(async p =>
    {
        var other = await AddPersonAsync(p.World.SpaceId, WhoMayAlsoPush);
        await PublishFromAsync(p, GitHttpsServer.Token, address: p.Address + "x");
        p.Server.Accepts = $"oauth2:{OtherToken}";
        await PublishFromAsync(p, OtherToken, address: p.Address + "x", person: other);
        (await SourcesAsync()).Select(s => s.UserId).ShouldBe([p.Person.UserId, other.UserId], ignoreOrder: true);

        p.Server.Accepts = $"oauth2:{(firstPublishes ? GitHttpsServer.Token : OtherToken)}";
        var run = await PublishFromAsync(p, person: firstPublishes ? p.Person : other);

        run.Status.ShouldBe(AppSetupStatus.Waiting, $"{run.ResultCode} {run.ResultDetail}");
        var source = (await SourcesAsync()).ShouldHaveSingleItem("what the other one gave is deleted");
        (source.ProjectId, source.UserId).ShouldBe((run.ProjectId, firstPublishes ? p.Person.UserId : other.UserId));
        source.AccessTokenDate.ShouldNotBeNull();
        (await TokenOfAsync(source)).ShouldContain(firstPublishes ? GitHttpsServer.Token : OtherToken);
    });

    [Fact]
    public Task ATokenGivenBeforeThereWasAnApp_IsNeverSomebodyElses_AlsoOnceThereIsOne() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await RemoveTokenAsync(p, projectId);
        await AddPersonsRowAsync(p, await Run<IAppSourceTokens, string>(t => Task.FromResult(t.Protect(GitHttpsServer.Token, null))));
        p.Server.AskedWithCredential.Clear();

        var colleague = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds);
        var run = await PublishFromAsync(p, projectId: projectId, person: colleague);

        run.ResultCode.ShouldBe(AppSetupResultCodes.SourceNeedsToken);
        p.Server.AskedWithCredential.ShouldBeEmpty();
    });

    [Fact]
    public Task TheAppsToken_IsFound_WhenItsPublisherAlsoHasOneOfTheirOwn() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await AddPersonsRowAsync(p, "not the one");
        (await SourcesAsync()).Select(s => s.Repository).Distinct().ShouldHaveSingleItem();
        var open = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.ProjectId, c.MachineId) = (null, null, p.Address, projectId, null));
        await SqlAsync($"UPDATE app_setup_run SET status = 'Running', claim = 7 WHERE id = {open.Id}");

        var (isHeld, token) = await Run<IAppSourceStore, (bool, AppSourceToken)>(s => s.FindTokenAsync(open.Id, 7, $"{p.Server.Url}/private/shop", CancellationToken.None));

        isHeld.ShouldBeTrue();
        token.ShouldBe(new AppSourceToken((await SourcesAsync()).Single(s => s.ProjectId == projectId).ProtectedAccessToken, false));
    });

    // Two runs of one package are never open together, so this is what the table itself holds against it.
    [Fact]
    public Task TwoRunsThatBecomeTheAppAtOnce_LeaveOneRow_OfTheLastOne() => WithPrivateRepositoryAsync(async p =>
    {
        var other = await AddPersonAsync(p.World.SpaceId, WhoMayAlsoPush);
        var first = await PublishFromAsync(p, GitHttpsServer.Token);
        await EndRunsAsync();
        p.Server.Accepts = $"oauth2:{OtherToken}";
        var second = await PublishFromAsync(p, OtherToken, first.ProjectId, person: other);
        await EndRunsAsync();
        await SqlAsync($"DELETE FROM app_source");
        await SqlAsync($"UPDATE app_setup_run SET protected_access_token = 'of ' || id");
        var place = AppSourcePlace.Of(p.Address);

        await Run<Squid.Core.Services.Assistant.Conversations.AssistantDb, bool>(async db =>
        {
            await using var one = await db.OpenAsync(CancellationToken.None);
            await using var two = await db.OpenAsync(CancellationToken.None);
            await using var ofOne = await one.BeginTransactionAsync();
            await using var ofTwo = await two.BeginTransactionAsync();

            (await AppSourceStore.KeepAsync(ofOne, first.Id, place, true, CancellationToken.None)).ShouldBe(AppSourceTokenChange.Remembered);
            var waiting = AppSourceStore.KeepAsync(ofTwo, second.Id, place, true, CancellationToken.None);
            (await Task.WhenAny(waiting, Task.Delay(500))).ShouldNotBe(waiting, "it waits for the first one");
            await ofOne.CommitAsync();
            await waiting.WaitAsync(TimeSpan.FromSeconds(30));
            await ofTwo.CommitAsync();

            return true;
        });

        var source = (await SourcesAsync()).ShouldHaveSingleItem();
        (source.ProjectId, source.UserId, source.ProtectedAccessToken).ShouldBe((first.ProjectId, other.UserId, $"of {second.Id}"));
    });

    private Task AddPersonsRowAsync(Private p, string token) => SqlAsync($"INSERT INTO app_source (space_id, package_id, address, repository, user_id, protected_access_token, access_token_date) VALUES ({p.World.SpaceId}, 'shop', {p.Address}, {p.Server.Url + "/private/shop"}, {p.Person.UserId}, {token}, now())");

    [Fact]
    public Task ATokenThatFoundNoApp_IsDeletedAfterADay_AndOneOfAnAppStays() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        p.Server.Create("private/api", ("a.txt", "x"));
        await PublishFromAsync(p, GitHttpsServer.Token, address: $"{p.Server.Url}/private/api/-/tree/main/none");
        (await SourcesAsync()).Count.ShouldBe(2);

        await SqlAsync($"UPDATE app_source SET updated_date = now() - interval '23 hours'");
        await SweepAsync();
        (await SourcesAsync()).Count.ShouldBe(2);

        await SqlAsync($"UPDATE app_source SET updated_date = now() - interval '25 hours'");
        await SweepAsync();
        (await SourcesAsync()).ShouldHaveSingleItem().ProjectId.ShouldBe(projectId);
    });

    [Fact]
    public Task ATokenLeftInARunThatIsOver_IsEmptied_AndOneOfAnOpenRunStays() => WithPrivateRepositoryAsync(async p =>
    {
        var over = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken) = (null, null, p.Address, GitHttpsServer.Token));
        await SqlAsync($"UPDATE app_setup_run SET status = 'Failed', finished_date = now() WHERE id = {over.Id}");
        var open = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken) = (null, null, p.Address, GitHttpsServer.Token));
        (await TokenWithRunAsync(over.Id)).ShouldNotBeNull("as a server that knows of no tokens leaves it");

        await SweepAsync();

        (await TokenWithRunAsync(over.Id)).ShouldBeNull();
        (await TokenWithRunAsync(open.Id)).ShouldNotBeNull();
    });

    // ── Only for this repository ──────────────────────────

    [Fact]
    public Task AnotherRepository_NeverGetsTheToken_AndDropsItOnceItIsPublished() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        p.Server.Create("private/secret", ("index.html", "x"));
        p.Server.Create("open", ("web/index.html", "open"));
        p.Server.AskedWithCredential.Clear();

        var colleague = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds);
        (await PublishFromAsync(p, projectId: projectId, address: $"{p.Server.Url}/private/secret", person: colleague)).ResultCode.ShouldBe(AppSetupResultCodes.SourceNeedsToken);

        string beforePublishing = null;
        Server.Meanwhile = ("source kept", async _ => beforePublishing = (await SourcesAsync()).Single().Repository);
        (await PublishFromAsync(p, projectId: projectId, address: $"{p.Server.Url}/open/-/tree/main/web")).Status.ShouldBe(AppSetupStatus.Waiting);
        beforePublishing.ShouldBe($"{p.Server.Url}/private/shop", "until something is published from there, the app keeps its repository and its token");

        var source = (await SourcesAsync()).Single();
        (source.Repository, source.ProtectedAccessToken, source.AccessTokenDate).ShouldBe(($"{p.Server.Url}/open", null, null));
        p.Server.AskedWithCredential.ShouldBeEmpty();
    });

    // ── Whose it is ───────────────────────────────────────

    [Fact]
    public Task WhoeverMayChangeTheApp_SeesWhoGaveTheToken_AlsoOnceTheyAreGone() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await SqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {p.Person.UserId}");

        (await ShownSourceAsync(projectId)).AccessGivenBy.ShouldBe(await NameOfAsync(p.Person));
        var colleague = await AddPersonAsync(p.World.SpaceId, WhoMayAlsoPush);
        (await PublishFromAsync(p, projectId: projectId, person: colleague)).Status.ShouldBe(AppSetupStatus.Waiting, "the token is the app's");
        await EndRunsAsync();

        await RemoveTokenAsync(p, projectId, colleague);
        (await ShownSourceAsync(projectId)).AccessGivenBy.ShouldBeNull();
    });

    // ── Taken away ────────────────────────────────────────

    [Fact]
    public Task ARemovedToken_IsGone_AlsoFromARunThatIsOpen() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var open = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken, c.ProjectId, c.MachineId) = (null, null, p.Address, GitHttpsServer.Token, projectId, null));

        await RemoveTokenAsync(p, projectId);

        var shown = await ShownSourceAsync(projectId);
        (shown.HasAccessToken, shown.AccessTokenDate, shown.Address).ShouldBe((false, null, p.Address));
        await RunQueuedAsync();
        (await StateAsync(open.Id)).Run.ResultCode.ShouldBe(AppSetupResultCodes.SourceNeedsToken);
        await RemoveTokenAsync(p, projectId);
    });

    [Fact]
    public Task ATokenRemovedWhileItIsUsed_DoesNotComeBack() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        Server.Meanwhile = ("source stored", _ => RemoveTokenAsync(p, projectId));

        (await PublishFromAsync(p, projectId: projectId)).Status.ShouldBe(AppSetupStatus.Waiting);

        (await SourcesAsync()).Single().ProtectedAccessToken.ShouldBeNull();
    });

    [Fact]
    public Task WhoeverMayNotChangeTheApp_RemovesNothing() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var reader = await AddPersonAsync(p.World.SpaceId, [Permission.ProjectView]);

        await Should.ThrowAsync<Squid.Core.Services.Authorization.Exceptions.PermissionDeniedException>(() => RemoveTokenAsync(p, projectId, reader));

        (await ShownSourceAsync(projectId)).HasAccessToken.ShouldBeTrue();
    });

    [Theory]
    [InlineData("project")]
    [InlineData("space")]
    public Task DeletingTheAppOrItsSpace_DeletesTheToken(string what) => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);

        if (what == "project") await SqlAsync($"DELETE FROM project WHERE id = {projectId}");
        else await SqlAsync($"DELETE FROM space WHERE id = {p.World.SpaceId}");

        (await SourcesAsync()).ShouldBeEmpty();
    });

    // ── A server that stops ───────────────────────────────

    [Theory]
    [InlineData("taken")]
    [InlineData("source stored")]
    [InlineData("source kept")]
    [InlineData("release made")]
    [InlineData("deployment made")]
    [InlineData("waiting")]
    public Task AServerThatStops_LeavesTheTokenToTheApp(string at) => WithPrivateRepositoryAsync(async p =>
    {
        var run = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken) = (null, null, p.Address, GitHttpsServer.Token));

        await RunQueuedUntilTheServerStopsAsync(at);
        await AnotherServerGoesOnAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        var source = (await SourcesAsync()).ShouldHaveSingleItem();
        source.ProjectId.ShouldBe(state.Run.ProjectId);
        (await TokenOfAsync(source)).ShouldContain(GitHttpsServer.Token);
        (await TokenWithRunAsync(run.Id)).ShouldBeNull();
    });

    // A constraint no row meets stands for whatever the database can have against it.
    [Fact]
    public Task ATokenThatCannotBeKept_StopsNoPublish_AndThePersonIsTold() => WithPrivateRepositoryAsync(async p =>
    {
        await SqlAsync($"ALTER TABLE app_source ADD CONSTRAINT keeps_nothing CHECK (false) NOT VALID");

        try
        {
            var run = await PublishFromAsync(p, GitHttpsServer.Token);

            run.Status.ShouldBe(AppSetupStatus.Waiting, $"{run.ResultCode} {run.ResultDetail}");
            AppSetupSources.Read(run.Source).AccessNotKept.ShouldBeTrue();
            (await TokenWithRunAsync(run.Id)).ShouldBeNull();
            (await SourcesAsync()).ShouldBeEmpty();
        }
        finally
        {
            await SqlAsync($"ALTER TABLE app_source DROP CONSTRAINT keeps_nothing");
        }
    });

    [Fact]
    public Task ARunTakenOver_WhoseTokenCannotBeRead_SaysSo() => WithPrivateRepositoryAsync(async p =>
    {
        var run = await StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.AccessToken) = (null, null, p.Address, GitHttpsServer.Token));

        await RunQueuedUntilTheServerStopsAsync("taken");
        await SqlAsync($"UPDATE app_setup_run SET protected_access_token = 'SQUID_ENCRYPTED_V2:AAAA' WHERE id = {run.Id}");
        await AnotherServerGoesOnAsync();

        (await StateAsync(run.Id)).Run.ResultCode.ShouldBe(AppSetupResultCodes.SourceTokenRefused);
    });

    // ── History and the key ───────────────────────────────

    [Fact]
    public Task TheHistory_SaysWhoGaveAndRemovedIt() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await PublishFromAsync(p, projectId: projectId);
        (await SaidAsync()).Count.ShouldBe(1, "using it is no change");
        await RemoveTokenAsync(p, projectId);

        var said = await SaidAsync();
        said.Count.ShouldBe(2);
        said[0].ShouldContain($"access for {p.Server.Url}/private/shop given by {await NameOfAsync(p.Person)}");
        said[1].ShouldContain($"access removed by {await NameOfAsync(p.Person)}");

        Task<List<string>> SaidAsync() => Run<SquidDbContext, List<string>>(db => db.Database.SqlQuery<string>($"SELECT event::text AS \"Value\" FROM event WHERE event::text LIKE '%PrivateRepository%' ORDER BY id").ToListAsync());
    });

    [Fact]
    public Task TheKeptToken_IsEncryptedAgain_WithTheRest() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var before = (await SourcesAsync()).Single().ProtectedAccessToken;
        var setting = new SecuritySetting(CurrentScope.Resolve<Microsoft.Extensions.Configuration.IConfiguration>()) { WriteFormat = "V3" };
        var encryption = new VariableEncryptionService(setting);

        var result = await Run<IRepository, AtRestRewrapTargetResult>(r => new AppSourceTokenAtRestRewrapTarget(r, encryption).RewrapAsync(10, TimeSpan.Zero));

        var after = (await SourcesAsync()).Single().ProtectedAccessToken;
        (result.RewrappedCount, result.RemainingCount, result.FailedCount).ShouldBe((1, 0, 0));
        after.ShouldNotBe(before);
        encryption.IsCurrentFormatAndKey(after).ShouldBeTrue();
        encryption.Decrypt(after, AppSourceTokens.Context).ShouldContain(GitHttpsServer.Token);
        (await Run<IEnumerable<IAtRestRewrapTarget>, List<string>>(targets => Task.FromResult(targets.Select(t => t.Name).ToList()))).ShouldContain("app_source.protected_access_token");
        (await PublishFromAsync(p, projectId: projectId)).Status.ShouldBe(AppSetupStatus.Waiting);
    });
}
