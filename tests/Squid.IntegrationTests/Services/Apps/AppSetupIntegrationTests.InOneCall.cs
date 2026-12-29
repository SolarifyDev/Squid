using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.UnitTests.Services.Git;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>A commit of the app's own repository, published by one call without a run: only the commit that was seen, within the limits and the time, and once.</summary>
public partial class AppSetupIntegrationTests
{
    private Task<PublishAppSourceResponseData> PublishCommitAsync(Private p, int projectId, string commit, Person person = null) =>
        AsAsync(person ?? p.Person, async m => (await m.SendAsync<PublishAppSourceCommand, PublishAppSourceResponse>(new PublishAppSourceCommand { SpaceId = p.World.SpaceId, ProjectId = projectId, SeenCommit = commit })).Data);

    private async Task<string> RefusedAsync(Private p, int projectId, string commit, Person person = null)
    {
        var refused = await Should.ThrowAsync<AppSourcePublishRefusedException>(() => PublishCommitAsync(p, projectId, commit, person));

        refused.Message.ShouldNotContain(GitHttpsServer.Token);
        (await Run<SquidDbContext, int>(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM app_source_read").SingleAsync())).ShouldBe(0, "a read that is over is not counted");

        return refused.Code;
    }

    private Task<List<Deployment>> DeploymentsAsync(int projectId) => ReadAsync(r => r.QueryNoTracking<Deployment>(d => d.ProjectId == projectId).OrderBy(d => d.Id).ToListAsync());

    private Task SetStateAsync(int taskId, string state) => SqlAsync($"UPDATE server_task SET state = {state} WHERE id = {taskId}");

    [Fact]
    public Task TheSeenCommit_IsPublished_WithTheKeptToken() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var before = (await SourcesAsync()).Single();
        await SqlAsync($"UPDATE app_source SET access_token_refused_date = now()");
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));

        var published = await PublishCommitAsync(p, projectId, commit.ToUpperInvariant());

        var version = (await VersionsAsync(before.PackageId))[^1];
        var deployments = await DeploymentsAsync(projectId);
        (published.Commit, published.Version, published.DeploymentId, published.TaskId, published.AlreadyPublished).ShouldBe((commit, version.Version, deployments[^1].Id, deployments[^1].TaskId, false));
        (PackageOrigins.Read(version.Origin, version.Sha256).Commit, deployments.Count, deployments[^1].DeployedBy, deployments[^1].EnvironmentId).ShouldBe((commit, 2, p.Person.UserId, deployments[0].EnvironmentId));

        var after = (await SourcesAsync()).Single();
        (after.ProtectedAccessToken, after.UserId, after.Address, after.AccessTokenRefusedDate).ShouldBe((before.ProtectedAccessToken, before.UserId, before.Address, null), "it only reads what is kept, and a token that works is no refused one");
        (await TablesThatHoldAsync(GitHttpsServer.Token)).ShouldBeEmpty();
    });

    [Fact]
    public Task AnotherCommitThanTheSeenOne_StoresAndPublishesNothing() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var seen = p.Repository.Commit("two", ("web/index.html", "two"));
        var now = p.Repository.Commit("three", ("web/index.html", "three"));

        var refused = await Should.ThrowAsync<AppSourcePublishRefusedException>(() => PublishCommitAsync(p, projectId, seen));

        (refused.Code, refused.Field).ShouldBe((AppSourcePublishRefusedException.CommitMoved, AppSourcePublishRefusedException.CommitField));
        refused.Message.ShouldContain(now);
        (await RefusedAsync(p, projectId, null)).ShouldBe(AppSourcePublishRefusedException.CommitNeeded);
        (await VersionsAsync((await SourcesAsync()).Single().PackageId)).Count.ShouldBe(1);
        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    [Fact]
    public Task WhatOnlyAPersonCanDo_IsSaidWithItsCode() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));

        p.Server.Accepts = $"oauth2:{OtherToken}";
        (await RefusedAsync(p, projectId, commit)).ShouldBe(AppSetupResultCodes.SourceTokenRefused);
        (await SourcesAsync()).Single().AccessTokenRefusedDate.ShouldNotBeNull();

        await RemoveTokenAsync(p, projectId);
        (await RefusedAsync(p, projectId, commit)).ShouldBe(AppSetupResultCodes.SourceNeedsToken);

        await SqlAsync($"UPDATE app_source SET address = NULL");
        (await RefusedAsync(p, projectId, commit)).ShouldBe(AppSourcePublishRefusedException.NoSource);
        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    // An address of another repository than the one the token was given for: a row like this is never written, and still the token goes nowhere.
    [Fact]
    public Task TheToken_GoesOnlyToItsOwnRepository() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var other = p.Server.Create("private/other", ("web/index.html", "x")).Git("rev-parse", "HEAD");
        await SqlAsync($"UPDATE app_source SET address = {$"{p.Server.Url}/private/other/-/tree/main/web"}");

        (await RefusedAsync(p, projectId, other)).ShouldBe(AppSourcePublishRefusedException.NoSource);

        p.Server.AskedWithCredential.ShouldNotContain(path => path.Contains("other"));
    });

    [Fact]
    public Task TheStepsAPersonChanged_AreTheirsToDecide() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        await ChangeTheScriptAsync(Mine);
        p.Repository.Git("rm", "--quiet", "web/index.html");
        var commit = p.Repository.Commit("a program", ("web/Dockerfile", "FROM scratch\nEXPOSE 80\n"));

        (await RefusedAsync(p, projectId, commit)).ShouldBe(AppSetupResultCodes.StepsChangedByHand);

        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    // ── Rights ────────────────────────────────────────────

    // The fetch takes time: whoever lost their rights meanwhile neither stores nor publishes.
    [Fact]
    public Task TheRights_AreAskedAgain_AfterTheFetch() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var colleague = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));
        p.Server.BeforeAnswer = () => SqlAsync($"DELETE FROM team_member WHERE user_id = {colleague.UserId}");

        await Should.ThrowAsync<Exception>(() => PublishCommitAsync(p, projectId, commit, colleague));

        (await VersionsAsync((await SourcesAsync()).Single().PackageId)).Count.ShouldBe(1, "nothing was stored");
        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    [Fact]
    public Task WhoMayNotPublishTheApp_IsRefused_BeforeTheRepositoryIsAsked() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var viewer = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds.Where(h => h != Permission.ProcessEdit));
        var asked = false;
        p.Server.BeforeAnswer = () => { asked = true; return Task.CompletedTask; };

        await Should.ThrowAsync<PermissionDeniedException>(() => PublishCommitAsync(p, projectId, p.Repository.Git("rev-parse", "HEAD"), viewer));

        asked.ShouldBeFalse();
    });

    // The command names the app and not where it runs, so the limit of a role to other environments is asked for the place it goes to.
    [Fact]
    public Task WhoMayDeployOnlyElsewhere_IsRefused() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var elsewhere = await AddAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = "Test", Slug = "test", SpaceId = p.World.SpaceId, SortOrder = 1 });
        var limited = await AddPersonAsync(p.World.SpaceId, WhatAPublisherHolds, (roles, id) => roles.SetEnvironmentScopeAsync(id, [elsewhere.Id]));
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));

        var asked = false;
        p.Server.BeforeAnswer = () => { asked = true; return Task.CompletedTask; };

        await Should.ThrowAsync<PermissionDeniedException>(() => PublishCommitAsync(p, projectId, commit, limited));

        asked.ShouldBeFalse("the repository is not read for somebody who may not publish it");

        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    // ── Limits and time ───────────────────────────────────

    [Fact]
    public Task ReadsAndRuns_CountTogether() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));

        for (var i = 0; i < Setting.MaxFetchingPerPerson; i++) await SqlAsync($"INSERT INTO app_source_read (space_id, user_id, until) VALUES ({p.World.SpaceId}, {p.Person.UserId}, now() + interval '1 minute')");

        await Should.ThrowAsync<AppSetupFetchLimitReachedException>(() => StartAsync(p.World, p.Person, c => (c.PackageId, c.Version, c.SourceAddress, c.ProjectId, c.MachineId) = (null, null, p.Address, projectId, null)), "a run waits for the reads");
        (await Should.ThrowAsync<AppSourcePublishRefusedException>(() => PublishCommitAsync(p, projectId, commit))).Code.ShouldBe(AppSourcePublishRefusedException.TooManyReads);

        // What a stopped server left counts no longer than its time.
        await SqlAsync($"UPDATE app_source_read SET until = now() - interval '1 second'");
        await SqlAsync($"INSERT INTO app_setup_run (space_id, user_id, package_id, status, step, seen_project_id, seen_deployment_id, max_publishes) SELECT {p.World.SpaceId}, {p.Person.UserId}, 'p' || n, 'Queued', 'Fetch', 0, 0, 1 FROM generate_series(1, {Setting.MaxFetchingPerPerson}) n");
        (await Should.ThrowAsync<AppSourcePublishRefusedException>(() => PublishCommitAsync(p, projectId, commit))).Code.ShouldBe(AppSourcePublishRefusedException.TooManyReads, "a read waits for the runs");

        await SqlAsync($"DELETE FROM app_setup_run WHERE step = 'Fetch'");
        (await PublishCommitAsync(p, projectId, commit)).Commit.ShouldBe(commit);
    });

    // Reads and runs that begin together would each count without the other, so they come one after another in a space.
    [Fact]
    public Task AReadThatBegins_WaitsForAnotherThatIsBeingCounted() => WithPrivateRepositoryAsync(p => Run<SquidDbContext>(async db =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext('app_setup_run'), {p.World.SpaceId})");
        await db.Database.ExecuteSqlAsync($"INSERT INTO app_source_read (space_id, user_id, until) SELECT {p.World.SpaceId}, {p.Person.UserId}, now() + interval '1 minute' FROM generate_series(1, {Setting.MaxFetchingPerPerson})");

        var reads = CurrentScope.Resolve<IAppSourceReads>();
        var second = Task.Run(() => reads.BeginAsync(p.World.SpaceId, p.Person.UserId, TimeSpan.FromMinutes(1), CancellationToken.None));
        (await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1)))).ShouldNotBe(second);
        await transaction.CommitAsync();

        await Should.ThrowAsync<AppSetupFetchLimitReachedException>(() => second);
    }));

    [Fact]
    public Task ARepositoryThatTakesTooLong_IsLeft() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));
        var usual = Setting.ReadSourceWithin;
        p.Server.BeforeAnswer = () => Task.Delay(TimeSpan.FromSeconds(20));

        try
        {
            Setting.ReadSourceWithin = TimeSpan.FromSeconds(1);
            var clock = System.Diagnostics.Stopwatch.StartNew();

            (await RefusedAsync(p, projectId, commit)).ShouldBe(AppSourcePublishRefusedException.TookTooLong);

            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "it does not wait for the host");
        }
        finally
        {
            Setting.ReadSourceWithin = usual;
        }

        (await SourcesAsync()).Single().AccessTokenRefusedDate.ShouldBeNull("a slow host refused nothing");
        (await DeploymentsAsync(projectId)).Count.ShouldBe(1);
    });

    // ── Once ──────────────────────────────────────────────

    // The points a server can stop at between storing the version and answering.
    [Theory]
    [InlineData("release made", 1)]
    [InlineData("deployment stored", 2)]
    public Task StoppedOnTheWay_AndAskedAgain_ThereIsOneVersionAndOneDeployment(string at, int deploymentsThen) => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));
        Server.StopAt = at;
        await Record.ExceptionAsync(() => PublishCommitAsync(p, projectId, commit));
        Server.StoppedAt.ShouldBe(at);
        (await DeploymentsAsync(projectId)).Count.ShouldBe(deploymentsThen);
        Server.StartAgain();
        Jobs.EnqueuedJobs.Clear();

        var published = await PublishCommitAsync(p, projectId, commit);
        var again = await PublishCommitAsync(p, projectId, commit);

        var deployments = await DeploymentsAsync(projectId);
        (deployments.Count, (await VersionsAsync((await SourcesAsync()).Single().PackageId)).Count).ShouldBe((2, 2));
        (published.AlreadyPublished, again.AlreadyPublished, again.DeploymentId, again.TaskId).ShouldBe((deploymentsThen == 2, true, deployments[^1].Id, deployments[^1].TaskId));
        Jobs.EnqueuedJobs.Count.ShouldBe(1, "a deployment that was stored and not queued is started, once");
    });

    [Theory]
    [InlineData(TaskState.Success, true)]
    [InlineData(TaskState.Paused, true)]
    [InlineData(TaskState.Failed, false)]
    [InlineData(TaskState.Cancelled, false)]
    [InlineData(TaskState.TimedOut, false)]
    public Task ADeploymentOfThisCommit_ThatDidNotFail_IsAnswered(string state, bool isAnswered) => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var first = (await DeploymentsAsync(projectId)).Single();
        await SetStateAsync(first.TaskId!.Value, state);

        var published = await PublishCommitAsync(p, projectId, p.Repository.Git("rev-parse", "HEAD"));

        published.AlreadyPublished.ShouldBe(isAnswered);
        (await DeploymentsAsync(projectId)).Count.ShouldBe(isAnswered ? 1 : 2);
    });

    [Fact]
    public Task SomebodyElsesPublish_DuringTheFetch_IsNotOverwritten() => WithPrivateRepositoryAsync(async p =>
    {
        var projectId = await PublishedAsync(p);
        var commit = p.Repository.Commit("two", ("web/index.html", "two"));
        var done = false;
        var first = (await DeploymentsAsync(projectId)).Single();

        // A deployment of the first version once more, as somebody rolling back would make it.
        p.Server.BeforeAnswer = async () =>
        {
            if (done) return;
            done = true;
            await AddAsync(new Deployment { Name = "back", SpaceId = first.SpaceId, ChannelId = first.ChannelId, ProjectId = projectId, ReleaseId = first.ReleaseId, EnvironmentId = first.EnvironmentId, TaskId = first.TaskId, Json = first.Json, MachineId = first.MachineId });
        };

        await Should.ThrowAsync<AppPublishedMeanwhileException>(() => PublishCommitAsync(p, projectId, commit));

        (await DeploymentsAsync(projectId)).Count.ShouldBe(2);
    });
}
