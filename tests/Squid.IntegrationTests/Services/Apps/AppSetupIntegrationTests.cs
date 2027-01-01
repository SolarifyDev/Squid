using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Machines;
using Squid.Message.Response;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using Squid.Message.Commands.Spaces;
using Squid.Message.Requests.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Spaces;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>
/// The runs that publish apps, on the real schema and through the real container: messages, permissions, publishing and every write. Only the deployment's own work is not done; the tests say how its task ends. A "server" is a
/// scope that takes the run, and can be stopped at any point; the next one starts from what is in the database.
/// </summary>
public partial class AppSetupIntegrationTests
{
    [Fact]
    public async Task ARun_PublishesAsWhoeverStartedIt_WaitsForTheDeployment_AndEndsWithIt()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        (run.Status, run.Step, run.ProjectId, run.TaskId).ShouldBe((AppSetupStatus.Queued, AppSetupStep.Prepare, null, null), "answered at once, before anything is published");
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));

        await RunQueuedAsync();

        var waiting = await StateAsync(run.Id);
        var deployment = await ReadAsync(r => r.QueryNoTracking<Deployment>().SingleAsync());

        (waiting.Run.Status, waiting.Run.Step).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify));
        (waiting.Run.ProjectId, waiting.Attempt.DeploymentId, waiting.Attempt.TaskId).ShouldBe((deployment.ProjectId, deployment.Id, deployment.TaskId));
        deployment.DeployedBy.ShouldBe(world.Owner.UserId, "the deployment is the person's, not the server's");
        (await ReadAsync(r => r.QueryNoTracking<Project>().SingleAsync())).CreatedBy.ShouldBe(world.Owner.UserId);
        (await ReadAsync(r => r.QueryNoTracking<ScopedUserRole>(role => role.UserId == world.Owner.UserId).CountAsync())).ShouldBe(1, "who publishes a new app owns it, as with a direct publish");

        await EndTaskAsync(deployment.TaskId.Value, "Success");
        await RunQueuedAsync();

        var over = await StateAsync(run.Id);
        (over.Run.Status, over.Run.ResultCode).ShouldBe((AppSetupStatus.Succeeded, null));
        over.Run.FinishedDate.ShouldNotBeNull();
        over.Attempt.FinishedDate.ShouldNotBeNull();
    }

    // Every point at which a server can be killed. What the next one does must come to exactly one of everything.
    [Theory]
    [InlineData("taken")]
    [InlineData("before the publish is counted")]
    [InlineData("publish counted")]
    [InlineData("release made")]
    [InlineData("deployment stored")]
    [InlineData("deployment made")]
    [InlineData("waiting")]
    public async Task AServerThatStopsWhilePublishing_LeavesNothingLost_AndNothingTwice(string at)
    {
        foreach (var isNewApp in new[] { true, false })
        {
            var world = await SetUpAsync();
            var app = isNewApp ? null : await PublishDirectlyAsync(world, world.Owner, "1.0.0");
            var before = await MadeAsync();
            var jobs = DeploymentJobs;
            var run = await StartAsync(world, change: c => (c.ProjectId, c.Version) = (app?.ProjectId, "1.0.1"));

            await RunQueuedUntilTheServerStopsAsync(at);
            await AnotherServerGoesOnAsync();

            var waiting = await StateAsync(run.Id);
            (waiting.Run.Status, waiting.Run.Step).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify), $"{at}: {waiting.Run.ResultCode} {waiting.Run.ResultDetail}");
            (await MadeAsync()).ShouldBe(new Made(1, before.Releases + 1, before.Deployments + 1, before.Tasks + 1), at);
            (await ReadAsync(r => r.QueryNoTracking<AppSetupAttempt>().CountAsync())).ShouldBe(1, "one publish, however often it is resumed");
            DeploymentJobs.ShouldBeGreaterThan(jobs, "a deployment nobody queued would never start");

            await EndTaskAsync(waiting.Attempt.TaskId.Value, "Success");
            await RunQueuedAsync();
            (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Succeeded);

            ClearDatabaseRecords();
            Jobs.EnqueuedJobs.Clear();
        }
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("before the end is written")]
    [InlineData("ended")]
    public async Task AServerThatStopsWhileReadingHowItEnded_IsFollowedByOneThatReadsItAgain(string at)
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);

        await EndTaskAsync(run.Attempt.TaskId.Value, "Success");
        await RunQueuedUntilTheServerStopsAsync(at);
        await AnotherServerGoesOnAsync();

        (await StateAsync(run.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Succeeded);
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    [Fact]
    public async Task ManyServersAtOnce_PublishOnce()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AdvanceAsync(run.Id)));

        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
        (await StateAsync(run.Id)).Run.Claim.ShouldBe(1, "one of them took it, the others found nothing to do");
    }

    // The first server is not dead, only cut off from the database for as long as its lease: it stops by itself before the second one may take over.
    [Fact]
    public async Task AServerThatCannotRenew_StopsBeforeAnotherOneTakesTheRun()
    {
        // The server gives up after three quarters of it, so a machine that stands still has five seconds before this could look wrong.
        Setting.Lease = TimeSpan.FromSeconds(20);

        var world = await SetUpAsync();
        var run = await StartAsync(world);
        var leftOfTheLease = TimeSpan.Zero;

        Server.CannotRenew = true;
        Server.Meanwhile = ("release made", async ct =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
            }
            finally
            {
                leftOfTheLease = await LeftOfTheLeaseAsync(run.Id);
            }
        });

        await RunQueuedAsync();

        leftOfTheLease.ShouldBeGreaterThan(TimeSpan.Zero, "nobody else could have it yet");
        (await MadeAsync()).Deployments.ShouldBe(0);
        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Running, "what it lost it does not touch");

        await AnotherServerGoesOnAsync();

        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    // Not by outwaiting a short lease: a machine that stands still for as long as that really loses the run. That a lease which ran out is taken over is held by other tests.
    [Fact]
    public async Task ALongStep_KeepsItsRun_ByRenewing()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        Server.Meanwhile = ("release made", async ct =>
        {
            await UntilTheLeaseIsRenewedAsync(run.Id, ct);
            await UntilTheLeaseIsRenewedAsync(run.Id, ct);
            await SweepAsync();
            await AdvanceAsync(run.Id);
        });

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.Claim).ShouldBe((AppSetupStatus.Waiting, 1), $"it renewed again and again, so nobody else got it. {state.Run.ResultDetail}");
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    // The fence: a server that was only slow, after another one took its run.
    [Fact]
    public async Task AHolderThatLostTheRun_WritesNothing()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        await Run<IAppSetupStore>(async store =>
        {
            var lease = TimeSpan.FromMinutes(1);
            var first = (await store.ClaimAsync(run.Id, "a", lease, 3, CancellationToken.None)).Value;
            await SqlAsync($"UPDATE app_setup_run SET lease_until = now() - interval '1 second'");
            var second = (await store.ClaimAsync(run.Id, "b", lease, 3, CancellationToken.None)).Value;

            (await store.RenewAsync(run.Id, first, lease, CancellationToken.None)).ShouldBeFalse();
            (await store.BeginPublishAsync(run.Id, first, CancellationToken.None)).ShouldBeFalse();
            await store.WaitForDeploymentAsync(run.Id, first, new AppSetupDeployment(1, 2, 3), CancellationToken.None);
            await store.FinishAsync(run.Id, first, AppSetupOutcome.Failed("x"), CancellationToken.None);
            await store.ReleaseAsync(run.Id, first, true);

            var state = await StateAsync(run.Id);
            (state.Run.Status, state.Run.Step, state.Run.Claim, state.Run.LeaseOwner, state.Run.ProjectId, state.Attempt).ShouldBe((AppSetupStatus.Running, AppSetupStep.Prepare, second, "b", null, null));
            (await store.RenewAsync(run.Id, second, lease, CancellationToken.None)).ShouldBeTrue();
        });
    }

    // ── What happened meanwhile ───────────────────────────

    [Theory]
    [InlineData("account disabled")]
    [InlineData("account deleted")]
    [InlineData("new password")]
    [InlineData("role taken away")]
    [InlineData("key revoked")]
    [InlineData("key deleted")]
    [InlineData("key expired")]
    [InlineData("key of somebody else")]
    public async Task WhoMayNoLongerPublish_PublishesNothing(string what)
    {
        var world = await SetUpAsync();
        var person = what.StartsWith("key") ? await WithKeyAsync(world.Owner) : world.Owner;
        var other = await AddPersonAsync(world.SpaceId);
        var run = await StartAsync(world, person);

        await (what switch
        {
            "account disabled" => SqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {person.UserId}"),
            "account deleted" => SqlAsync($"DELETE FROM user_account WHERE id = {person.UserId}"),
            "new password" => SqlAsync($"UPDATE user_account SET sign_in_version = sign_in_version + 1 WHERE id = {person.UserId}"),
            "role taken away" => SqlAsync($"DELETE FROM team_member WHERE user_id = {person.UserId}"),
            "key revoked" => SqlAsync($"UPDATE user_account_api_key SET is_disabled = true WHERE id = {person.ApiKeyId}"),
            "key deleted" => SqlAsync($"DELETE FROM user_account_api_key WHERE id = {person.ApiKeyId}"),
            "key expired" => SqlAsync($"UPDATE user_account_api_key SET expires_at = now() - interval '1 minute' WHERE id = {person.ApiKeyId}"),
            _ => SqlAsync($"UPDATE user_account_api_key SET user_account_id = {other.UserId} WHERE id = {person.ApiKeyId}")
        });

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.AccessLost));
        state.Run.ResultDetail.ShouldNotBeNullOrWhiteSpace();
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    // A password changed after the start does not end what a key started, and a key does not outlive its own revocation by the person's sign-in.
    [Fact]
    public async Task ARunOfAKey_StandsWithItsKey_NotWithTheWebSignIn()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world, await WithKeyAsync(world.Owner));

        await SqlAsync($"UPDATE user_account SET sign_in_version = sign_in_version + 1 WHERE id = {world.Owner.UserId}");
        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);
    }

    // Two at once, each on its own flow: neither sees the other, and the server's own work around them stays the server's.
    [Fact]
    public async Task WorkDoneAsPeople_IsKeptApart()
    {
        var world = await SetUpAsync();
        var people = new List<Person> { world.Owner };

        for (var i = 0; i < 7; i++) people.Add(await AddPersonAsync(world.SpaceId));

        await Run<IActingPersonRunner, Microsoft.AspNetCore.Http.IHttpContextAccessor>(async (runner, accessor) =>
        {
            var seen = await Task.WhenAll(people.Select(p => runner.RunAsync(new ActingPerson(p.UserId, world.SpaceId, null, 0), async (_, ct) =>
            {
                await Task.Delay(50, ct);

                return accessor.HttpContext.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)!.Value;
            }, CancellationToken.None)));

            seen.ShouldBe(people.Select(p => p.UserId.ToString()));
            accessor.HttpContext.ShouldBeNull();
        });
    }

    [Theory]
    [InlineData("another version", AppSetupResultCodes.Superseded)]
    [InlineData("the same version by somebody else", AppSetupResultCodes.Superseded)]
    [InlineData("a day passed", AppSetupResultCodes.Expired)]
    [InlineData("the app was deleted", AppSetupResultCodes.Refused)]
    [InlineData("the version was deleted", AppSetupResultCodes.Refused)]
    [InlineData("the server was deleted", AppSetupResultCodes.Refused)]
    public async Task ARunThatComesTooLate_PublishesNothing_AndSaysWhy(string what, string code)
    {
        var world = await SetUpAsync();
        var app = await PublishDirectlyAsync(world, world.Owner, "1.0.0");
        var run = await StartAsync(world, change: c => (c.ProjectId, c.Version) = (app.ProjectId, "1.0.1"));

        if (what == "another version") await PublishDirectlyAsync(world, world.Owner, "1.0.2", app.ProjectId);
        if (what == "the same version by somebody else") await PublishDirectlyAsync(world, await AddPersonAsync(world.SpaceId), "1.0.1", app.ProjectId);
        if (what == "a day passed") await SqlAsync($"UPDATE app_setup_run SET created_date = now() - interval '25 hours'");
        if (what == "the app was deleted") await SqlAsync($"DELETE FROM project WHERE id = {app.ProjectId}");
        if (what == "the version was deleted") await SqlAsync($"DELETE FROM builtin_package WHERE version = '1.0.1'");

        if (what == "the server was deleted") await SqlAsync($"DELETE FROM machine");

        var before = await MadeAsync();
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, code), state.Run.ResultDetail);
        if (code == AppSetupResultCodes.Superseded) AppSetupProjection.Describe(state).Help.ShouldBeNull("the publish that overtook it is newer, and only the newest has help");
        (await MadeAsync()).ShouldBe(before);
    }

    // The package became an app of somebody else after the run was started: it is neither taken over nor published to.
    [Fact]
    public async Task ANewApp_WhosePackageSomebodyElsePublishedMeanwhile_IsRefused()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        await PublishDirectlyAsync(world, await AddPersonAsync(world.SpaceId), "1.0.1");
        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.ShouldSatisfyAllConditions(r => r.ResultCode.ShouldBe(AppSetupResultCodes.Refused), r => r.ProjectId.ShouldBeNull());
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    // A version can be uploaded again with another file. What goes online is the file that was there when the person pressed Publish, or nothing.
    [Theory]
    [InlineData(true, "another file", true)]
    [InlineData(false, "another file", true)]
    [InlineData(true, "another file, before it was started from a page that showed the first", true)]
    [InlineData(true, "the same file", false)]
    [InlineData(true, "another file in another space", false)]
    [InlineData(true, "another file, and the run is an older server's", false)]
    public async Task ARun_PublishesTheFileItWasStartedWith_OrNothing(bool isNew, string what, bool isRefused)
    {
        var world = await SetUpAsync();
        var app = isNew ? null : await PublishDirectlyAsync(world, world.Owner, "1.0.0");
        var chosen = Zip(("index.html", "chosen"));
        var uploadedLater = what == "the same file" ? chosen : Zip(("index.html", "uploaded later"));
        var spaceId = what == "another file in another space" ? await AddOtherSpaceAsync() : world.SpaceId;
        await PushAsync(world.SpaceId, PackageId, "1.0.1", chosen, replace: true);
        var shown = what.Contains("from a page") ? Convert.ToHexString(SHA256.HashData(chosen)) : null;

        if (shown != null) await PushAsync(spaceId, PackageId, "1.0.1", uploadedLater, replace: true);
        var run = await StartAsync(world, change: c => (c.ProjectId, c.PackageId, c.Version, c.PackageSha256) = (app?.ProjectId, PackageId.ToUpperInvariant(), "1.0.1", shown));
        if (shown == null) await PushAsync(spaceId, PackageId, "1.0.1", uploadedLater, replace: true);

        if (what.EndsWith("older server's")) await SqlAsync($"UPDATE app_setup_run SET package_sha256 = NULL");

        var before = await MadeAsync();
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);

        if (!isRefused)
        {
            state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);
            return;
        }

        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Refused), state.Run.ResultDetail);
        state.Run.ResultDetail.ShouldContain("uploaded again with another file");
        (await MadeAsync()).ShouldBe(before);

        // Started again it is the new file that was chosen.
        var again = await StartAsync(world, change: c => (c.ProjectId, c.Version) = (app?.ProjectId, "1.0.1"));
        await RunQueuedAsync();
        (await StateAsync(again.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);
    }

    // An app they already had when they asked for a new one is not the one the run made: publishing decides, and refuses.
    [Fact]
    public async Task AnAppTheyHadAlready_IsNotTakenForTheNewOne()
    {
        var world = await SetUpAsync();
        await PublishDirectlyAsync(world, world.Owner, "1.0.1");
        var run = await StartAsync(world);

        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.ShouldSatisfyAllConditions(r => r.ResultCode.ShouldBe(AppSetupResultCodes.Refused), r => r.ProjectId.ShouldBeNull());
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    [Theory]
    [InlineData("Success", AppSetupStatus.Succeeded, null)]
    [InlineData("Cancelled", AppSetupStatus.Cancelled, null)]
    [InlineData("TimedOut", AppSetupStatus.Failed, "unknown")]
    [InlineData("Failed", AppSetupStatus.Failed, "unknown")]
    [InlineData("Failed with a reason", AppSetupStatus.Failed, "error_status")]
    [InlineData("Cancelled with a reason", AppSetupStatus.Failed, "superseded")]
    [InlineData("Cancelled after a failure", AppSetupStatus.Cancelled, null)]
    [InlineData("the task is gone", AppSetupStatus.Failed, "app_deleted")]
    [InlineData("the app is gone", AppSetupStatus.Failed, "app_deleted")]
    [InlineData("the space is gone", AppSetupStatus.Failed, "app_deleted")]
    public async Task ARun_EndsAsItsDeployment(string how, AppSetupStatus status, string code)
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);
        var taskId = run.Attempt.TaskId.Value;

        var reported = how == "Cancelled after a failure" ? "error_status" : how.EndsWith("with a reason") ? code : null;

        if (reported != null) await Run<IRepository>(r => r.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.JSON, PublishOutcomeJson.With(null, new PublishOutcome { FailureCode = reported, FailureDetail = "/up" })), CancellationToken.None));
        if (how == "the task is gone") await SqlAsync($"DELETE FROM server_task");
        else if (how == "the app is gone") await SqlAsync($"DELETE FROM project");
        else if (how == "the space is gone") await SqlAsync($"DELETE FROM space");
        else await SqlAsync($"UPDATE server_task SET state = {how.Split(' ')[0]}");

        // Nobody announced it: the sweep alone finds it.
        await SweepAsync();
        await RunQueuedAsync();

        var over = await StateAsync(run.Run.Id);
        (over.Run.Status, over.Run.ResultCode, over.Attempt.ResultCode).ShouldBe((status, code, code));
        over.Run.ResultDetail.ShouldBe(how.EndsWith("with a reason") ? "/up" : null);
    }

    // A deployment that nobody runs just then ends with the stop itself, and no pipeline is there to announce it. No sweep here.
    [Theory]
    [InlineData("Paused", "the app", true)]
    [InlineData("Paused", "the task", true)]
    [InlineData("Pending", "the app", true)]
    [InlineData("Pending", "the task", true)]
    [InlineData("Cancelling", "by force", true)]
    [InlineData("Executing", "the app", false)]
    [InlineData("Executing", "the task", false)]
    public async Task StoppingTheDeployment_EndsTheRunAtOnce_WhenItIsOverWithIt(string state, string from, bool isOver)
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);
        var taskId = run.Attempt.TaskId.Value;
        await SqlAsync($"UPDATE server_task SET state = {state}, last_modified_date = now() - interval '1 hour' WHERE id = {taskId}");

        if (from == "the app") await CancelAsync(world, run.Run.Id);
        else if (from == "the task") await AsAsync(world.Owner, m => m.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(new CancelServerTaskCommand { TaskId = taskId }));
        else await AsAsync(world.Owner, m => m.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(new ForceCancelServerTaskCommand { TaskId = taskId }));

        await RunQueuedAsync();

        (await StateAsync(run.Run.Id)).Run.Status.ShouldBe(isOver ? AppSetupStatus.Cancelled : AppSetupStatus.Waiting);
    }

    [Theory]
    [InlineData("Paused")]
    [InlineData("Pending")]
    public async Task StoppingADeploymentNoRunWaitsFor_StopsIt_AndWakesNobody(string state)
    {
        var world = await SetUpAsync();
        var waiting = await PublishedRunAsync(world);
        var other = await PublishDirectlyAsync(world, world.Owner, "1.0.0", waiting.Run.ProjectId);
        await SqlAsync($"UPDATE server_task SET state = {state} WHERE id = {other.TaskId}");

        await AsAsync(world.Owner, m => m.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(new CancelServerTaskCommand { TaskId = other.TaskId }));

        Jobs.EnqueuedJobs.OfType<System.Linq.Expressions.Expression<Func<IMediator, Task>>>().ShouldBeEmpty();
        (await StateAsync(waiting.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting, "its own deployment goes on");
        (await Run<IRepository, string>(r => r.QueryNoTracking<ServerTask>(t => t.Id == other.TaskId).Select(t => t.State).SingleAsync())).ShouldBe("Cancelled");
    }

    // The deployment is over before the run says that it waits for it: nobody would announce it again.
    [Fact]
    public async Task ADeploymentThatEndsAtOnce_IsNotMissed()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        Server.Meanwhile = ("deployment made", _ => SqlAsync($"UPDATE server_task SET state = 'Success'"));
        await RunQueuedAsync();

        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Queued, "woken by its own waiting");
    }

    [Theory]
    [InlineData("Pending", "Active [cancel]")]
    [InlineData("Executing", "Active [cancel]")]
    [InlineData("Paused", "NeedsPerson [open_task cancel]")]
    [InlineData("Cancelling", "Active []")]
    public async Task ADeploymentThatGoesOn_IsWaitedFor_AndEveryAnswerSaysWhatCanBeDone(string state, string deploying)
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);

        await EndTaskAsync(run.Attempt.TaskId.Value, state);
        await SweepAsync();
        Jobs.EnqueuedJobs.OfType<System.Linq.Expressions.Expression<Func<IMediator, Task>>>().ShouldBeEmpty();
        (await StateAsync(run.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);

        var one = await AsAsync(world.Owner, async m => (await m.RequestAsync<GetAppSetupRequest, GetAppSetupResponse>(new GetAppSetupRequest { SpaceId = world.SpaceId, SetupId = run.Run.Id })).Data);
        var listed = await AsAsync(world.Owner, async m => (await m.RequestAsync<ListAppSetupsRequest, ListAppSetupsResponse>(new ListAppSetupsRequest { SpaceId = world.SpaceId })).Data.Items.Single());
        var live = (await LiveAsync(run.Run.Id)).State.ShouldBeOfType<AppSetupDto>();

        foreach (var answer in new[] { one, listed, live }) Describe(answer.Items).ShouldBe($"prepare Done [], deploy {deploying}");
    }

    private static string Describe(List<AppSetupItemDto> items) => string.Join(", ", items.Select(i => $"{i.Code} {i.State} [{string.Join(' ', i.Actions)}]"));

    [Fact]
    public async Task ARunLeftTooOften_Ends_AndOneLetGoByAStoppingServer_DoesNot()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        await Run<IAppSetupStore>(async store =>
        {
            for (var i = 0; i < 5; i++) await store.ReleaseAsync(run.Id, (await store.ClaimAsync(run.Id, "a", TimeSpan.FromMinutes(1), 3, CancellationToken.None)).Value, failed: false);
        });
        (await StateAsync(run.Id)).Run.Failures.ShouldBe(0);

        for (var i = 0; i < 3; i++)
        {
            Server.StopAt = "taken";
            await Should.ThrowAsync<ServerStoppedException>(() => AdvanceAsync(run.Id));
            Server.StartAgain();
            await SqlAsync($"UPDATE app_setup_run SET lease_until = now() - interval '1 second'");
        }

        await Run<IAppSetupStore>(async store => (await store.ClaimAsync(run.Id, "a", TimeSpan.FromMinutes(1), 3, CancellationToken.None)).ShouldNotBeNull("the third stop is counted when somebody takes it again"));
        await SqlAsync($"UPDATE app_setup_run SET lease_until = now() - interval '1 second'");
        await SweepAsync();

        (await StateAsync(run.Id)).Run.ShouldSatisfyAllConditions(r => r.Status.ShouldBe(AppSetupStatus.Failed), r => r.ResultCode.ShouldBe(AppSetupResultCodes.Interrupted), r => r.FinishedDate.ShouldNotBeNull());
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    // Interrupted after it counted its publish: the attempt is over with the run, not open for ever.
    [Fact]
    public async Task ARunInterruptedWhilePublishing_EndsItsAttemptToo()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        Server.StopAt = "publish counted";
        await Should.ThrowAsync<Exception>(RunQueuedAsync);
        Server.StartAgain();
        await SqlAsync($"UPDATE app_setup_run SET failures = 3, lease_until = now() - interval '1 second'");
        await SweepAsync();

        var state = await StateAsync(run.Id);
        state.Run.ResultCode.ShouldBe(AppSetupResultCodes.Interrupted);
        state.Attempt.ResultCode.ShouldBe(AppSetupResultCodes.Interrupted);
        state.Attempt.FinishedDate.ShouldBe(state.Run.FinishedDate);
    }

    // The same person planned the same version for later, and that server stopped before it queued it: it still starts when it was planned for.
    [Fact]
    public async Task ADeploymentPlannedForLater_IsNotStartedEarly()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        Server.StopAt = "deployment stored";
        await Should.ThrowAsync<Exception>(RunQueuedAsync);
        await SqlAsync($"UPDATE server_task SET queue_time = date_trunc('second', now()) + interval '2 hours'");
        var planned = await ReadAsync(r => r.QueryNoTracking<ServerTask>().SingleAsync());
        await AnotherServerGoesOnAsync();

        DeploymentJobs.ShouldBe(0);
        Jobs.ScheduledFor.ShouldBe([planned.QueueTime]);
        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);
        (await ReadAsync(r => r.QueryNoTracking<ServerTask>().SingleAsync())).JobId.ShouldNotBeNullOrEmpty();
    }

    // ── Starting ──────────────────────────────────────────

    [Fact]
    public async Task OnePackage_HasOneOpenRun_WhoeverStartsTheOther_AndWhateverTheCase()
    {
        var world = await SetUpAsync();
        var other = await AddPersonAsync(world.SpaceId);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => TryStartAsync(world, i % 2 == 0 ? world.Owner : other, i % 3 == 0 ? PackageId.ToUpperInvariant() : PackageId)));

        var started = results.Single(r => r.Run != null).Run;
        var refusals = results.Where(r => r.Refusal != null).Select(r => r.Refusal.ShouldBeOfType<AppSetupInProgressException>()).ToList();
        refusals.Count.ShouldBe(5);

        var mine = (await TryStartAsync(world, started.Id == 0 ? null : await StarterAsync(started.Id), PackageId)).Refusal.ShouldBeOfType<AppSetupInProgressException>();
        var notMine = (await TryStartAsync(world, await StarterAsync(started.Id) == world.Owner ? other : world.Owner, PackageId)).Refusal.ShouldBeOfType<AppSetupInProgressException>();
        mine.SetupId.ShouldBe(started.Id);
        notMine.SetupId.ShouldBeNull("a run without an app is nobody else's to know");
        notMine.Message.ShouldNotContain(started.Id.ToString());

        await CancelAsync(world, started.Id, await StarterAsync(started.Id));
        (await TryStartAsync(world, other, PackageId)).Run.ShouldNotBeNull("the first one is over");
    }

    // Refusing the second one must not tell somebody who cannot see the app which run it is.
    [Fact]
    public async Task ARunOfAnAppTheyCannotSee_IsNotNamedToWhoeverStartsTheSamePackage()
    {
        var world = await SetUpAsync();
        var elsewhere = await AddAsync(new Project { Name = "Other", Slug = "other", SpaceId = world.SpaceId, Json = "{}", IncludedLibraryVariableSetIds = "[]" });
        var limited = await AddPersonAsync(world.SpaceId, limit: (roles, id) => roles.SetProjectScopeAsync(id, [elsewhere.Id]));
        var colleague = await AddPersonAsync(world.SpaceId);
        var run = await StartAsync(world);
        await RunQueuedAsync();

        var hidden = await Should.ThrowAsync<AppSetupInProgressException>(() => StartAsync(world, limited, c => c.ProjectId = elsewhere.Id));
        var seen = await Should.ThrowAsync<AppSetupInProgressException>(() => StartAsync(world, colleague));

        hidden.SetupId.ShouldBeNull();
        seen.SetupId.ShouldBe(run.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManyStartsAtOnce_NeverPassTheLimit(bool ofOnePerson)
    {
        var world = await SetUpAsync();
        var (perPerson, perSpace) = ofOnePerson ? (3, 100) : (100, 3);
        var people = ofOnePerson ? [world.Owner] : new[] { world.Owner, await AddPersonAsync(world.SpaceId) };

        await Run<IAppSetupStore>(async store =>
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
            {
                try
                {
                    return await store.AddAsync(new AppSetupRun { SpaceId = world.SpaceId, UserId = people[i % people.Length].UserId, PackageId = $"package-{i}", Version = "1.0.0" }, new AppSetupExtras(null, []), new AppSetupLimits(perPerson, perSpace, 100, 100, 100), CancellationToken.None);
                }
                catch (AppSetupLimitReachedException ex)
                {
                    ex.Limit.ShouldBe(3);
                    return null;
                }
            }));

            results.Count(id => id != null).ShouldBe(3);
            (await store.AddAsync(new AppSetupRun { SpaceId = world.SpaceId + 1, UserId = world.Owner.UserId, PackageId = "elsewhere", Version = "1.0.0" }, new AppSetupExtras(null, []), new AppSetupLimits(perPerson, perSpace, 100, 100, 100), CancellationToken.None)).ShouldNotBeNull("another space counts for itself");
        });
    }

    [Theory]
    [InlineData(Permission.FeedView)]
    [InlineData(Permission.MachineView)]
    [InlineData(Permission.ProjectCreate)]
    [InlineData(Permission.ProcessEdit)]
    [InlineData(Permission.ReleaseCreate)]
    [InlineData(Permission.ReleaseEdit)]
    [InlineData(Permission.DeploymentCreate)]
    public async Task WhoMayNotPublish_StartsNoRun(Permission missing)
    {
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhatAPublisherHolds.Where(p => p != missing));

        await Should.ThrowAsync<PermissionDeniedException>(() => StartAsync(world, person));
        (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>().CountAsync())).ShouldBe(0);
    }

    // Work of the server itself has no person whose rights could be asked later.
    [Fact]
    public async Task TheServerItself_StartsNoRun()
    {
        var world = await SetUpAsync();

        await Should.ThrowAsync<ActingPersonLostException>(() => Run<IMediator>(m => m.SendAsync<StartAppSetupCommand, StartAppSetupResponse>(new StartAppSetupCommand { SpaceId = world.SpaceId, PackageId = PackageId, Version = "1.0.0" })));
    }

    // ── Seeing and cancelling ─────────────────────────────

    [Fact]
    public async Task ARunWithoutAnApp_IsOnlyItsStarters_AndThenEverybodysWhoSeesTheApp()
    {
        var world = await SetUpAsync();
        var colleague = await AddPersonAsync(world.SpaceId);
        var elsewhere = await AddAsync(new Project { Name = "Other", Slug = "other", SpaceId = world.SpaceId, Json = "{}", IncludedLibraryVariableSetIds = "[]" });
        var limited = await AddPersonAsync(world.SpaceId, limit: (roles, id) => roles.SetProjectScopeAsync(id, [elsewhere.Id]));
        var run = await StartAsync(world);

        (await SeesAsync(world, world.Owner, run.Id)).ShouldBe((true, true));
        (await SeesAsync(world, colleague, run.Id)).ShouldBe((false, false));
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => CancelAsync(world, run.Id, colleague));

        await RunQueuedAsync();

        (await SeesAsync(world, world.Owner, run.Id)).ShouldBe((true, true));
        (await SeesAsync(world, colleague, run.Id)).ShouldBe((true, true));
        (await SeesAsync(world, limited, run.Id)).ShouldBe((false, false));
        await Should.ThrowAsync<Exception>(() => CancelAsync(world, run.Id, limited));
        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);

        await SqlAsync($"DELETE FROM project WHERE id <> {elsewhere.Id}");
        (await SeesAsync(world, colleague, run.Id)).ShouldBe((true, true), "what a deleted app leaves is seen by the same people");
        (await SeesAsync(world, limited, run.Id)).ShouldBe((false, false));
    }

    // The items are read by whoever may read the run, so they must not say more than its state: no name, no id, of a task, a server, a package or another deployment.
    [Fact]
    public async Task WhoSeesTheAppButNeitherItsTaskNorItsServer_IsToldNoMoreByTheItems()
    {
        var world = await SetUpAsync();
        var elsewhere = await AddAsync(new Squid.Core.Persistence.Entities.Deployments.Environment { Name = "Elsewhere", Slug = "elsewhere", SpaceId = world.SpaceId });
        var person = await AddPersonAsync(world.SpaceId, [Permission.ProjectView, Permission.DeploymentView, Permission.MachineView], (roles, id) => roles.SetEnvironmentScopeAsync(id, [elsewhere.Id]));
        var run = await PublishedRunAsync(world);
        await EndTaskAsync(run.Attempt.TaskId.Value, "Paused");

        await Should.ThrowAsync<PermissionDeniedException>(() => AsAsync(person, m => m.RequestAsync<GetServerTaskDetailsRequest, GetServerTaskDetailsResponse>(new GetServerTaskDetailsRequest { TaskId = run.Attempt.TaskId.Value })));
        await Should.ThrowAsync<PermissionDeniedException>(() => AsAsync(person, m => m.RequestAsync<GetMachineRequest, GetMachineResponse>(new GetMachineRequest { SpaceId = world.SpaceId, Id = world.MachineId })));

        var seen = await AsAsync(person, async m => (await m.RequestAsync<GetAppSetupRequest, GetAppSetupResponse>(new GetAppSetupRequest { SpaceId = world.SpaceId, SetupId = run.Run.Id })).Data);

        JsonSerializer.Serialize(seen.Items).ShouldBe("""[{"Code":"prepare","State":"Done","Actions":[]},{"Code":"deploy","State":"NeedsPerson","Actions":["open_task","cancel"]}]""");
    }

    [Fact]
    public async Task WhoMayPublishOnlyInOneGroup_FollowsTheirRunFromTheStart()
    {
        var world = await SetUpAsync();
        var groupId = await ReadAsync(r => r.QueryNoTracking<ProjectGroup>().Select(g => g.Id).SingleAsync());
        var person = await AddPersonAsync(world.SpaceId, limit: (roles, id) => roles.SetProjectGroupScopeAsync(id, [groupId]));
        var run = await StartAsync(world, person);

        (await SeesAsync(world, person, run.Id)).ShouldBe((true, true));
        await RunQueuedAsync();
        (await SeesAsync(world, person, run.Id)).ShouldBe((true, true));
        (await StateAsync(run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);
    }

    [Fact]
    public async Task ARunOfAnotherSpace_IsNotFound()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);
        var space = await AddAsync(new Squid.Core.Persistence.Entities.Deployments.Space { Name = "Other", Slug = "other", Json = "{}" });

        await SqlAsync($"UPDATE app_setup_run SET space_id = {space.Id}");

        (await SeesAsync(world, world.Owner, run.Id)).ShouldBe((false, false));

        // Somebody whose role holds in every space reaches it too, but only by asking in its own space.
        await SqlAsync($"UPDATE scoped_user_role SET space_id = NULL");
        (await SeesAsync(world, world.Owner, run.Id)).ShouldBe((false, false));
        (await SeesAsync(world with { SpaceId = space.Id }, world.Owner, run.Id)).ShouldBe((true, true));
    }

    [Fact]
    public async Task CancellingBeforeItPublished_EndsItAtOnce_AndNothingIsPublished()
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);

        (await CancelAsync(world, run.Id)).Status.ShouldBe(AppSetupStatus.Cancelled);
        await RunQueuedAsync();

        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
        (await CancelAsync(world, run.Id)).Status.ShouldBe(AppSetupStatus.Cancelled, "over: answered as it is");
    }

    // The two meet on the run's row: whichever is second sees the first.
    [Theory]
    [InlineData("before the publish is counted", true)]
    [InlineData("release made", false)]
    public async Task CancellingWhileAServerWorksOnIt(string at, bool isInTime)
    {
        var world = await SetUpAsync();
        var run = await StartAsync(world);
        Exception refusal = null;

        Server.Meanwhile = (at, async _ => refusal = await Record.ExceptionAsync(() => CancelAsync(world, run.Id)));
        await RunQueuedAsync();

        if (isInTime) refusal.ShouldBeNull();
        else refusal.ShouldBeOfType<AppSetupBusyException>();

        (await StateAsync(run.Id)).Run.Status.ShouldBe(isInTime ? AppSetupStatus.Cancelled : AppSetupStatus.Waiting);
        (await MadeAsync()).Deployments.ShouldBe(isInTime ? 0 : 1);
    }

    [Fact]
    public async Task CancellingADeployment_AsksForTheRightToCancelTasks_AndTheRunEndsWithIt()
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);
        var without = await AddPersonAsync(world.SpaceId, WhatAPublisherHolds.Where(p => p != Permission.TaskCancel));

        await Should.ThrowAsync<PermissionDeniedException>(() => CancelAsync(world, run.Run.Id, without));
        (await StateAsync(run.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Waiting);

        await CancelAsync(world, run.Run.Id);
        (await ReadAsync(r => r.QueryNoTracking<ServerTask>().Select(t => t.State).SingleAsync())).ShouldBe("Cancelled");

        await SweepAsync();
        await RunQueuedAsync();
        (await StateAsync(run.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Cancelled);
    }

    [Fact]
    public async Task TheStream_ReadsTheRun_AndSaysWhenItIsOver()
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);

        var open = await LiveAsync(run.Run.Id);
        open.Finished.ShouldBeFalse();
        open.State.ShouldBeOfType<AppSetupDto>().TaskId.ShouldBe(run.Attempt.TaskId);

        await SqlAsync($"UPDATE server_task SET state = 'Success'");
        await SweepAsync();
        await RunQueuedAsync();

        (await LiveAsync(run.Run.Id)).Finished.ShouldBeTrue();
        (await LiveAsync(run.Run.Id + 1)).ShouldBeNull();
    }

    // ── Cleaning up ───────────────────────────────────────

    [Fact]
    public async Task OldFinishedRuns_AreDeleted_WithTheirAttempts_AndNothingElse()
    {
        var world = await SetUpAsync();
        var run = await PublishedRunAsync(world);

        await SqlAsync($"UPDATE app_setup_run SET created_date = now() - interval '90 days'");
        await DeleteFinishedAsync();
        (await StateAsync(run.Run.Id)).ShouldNotBeNull("not over, however old");

        await EndTaskAsync(run.Attempt.TaskId.Value, "Success");
        await RunQueuedAsync();
        await SqlAsync($"UPDATE app_setup_run SET finished_date = now() - interval '29 days'");
        await DeleteFinishedAsync();
        (await StateAsync(run.Run.Id)).ShouldNotBeNull();

        await SqlAsync($"UPDATE app_setup_run SET finished_date = now() - interval '31 days'");
        await DeleteFinishedAsync();
        (await StateAsync(run.Run.Id)).ShouldBeNull();
        (await ReadAsync(r => r.QueryNoTracking<AppSetupAttempt>().CountAsync())).ShouldBe(0);
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1), "what it published stays");
    }

    [Fact]
    public async Task ManyOldRuns_GoInBatches_ByOneServerAtATime()
    {
        await SqlAsync($"INSERT INTO app_setup_run (space_id, user_id, package_id, version, seen_project_id, seen_deployment_id, status, step, finished_date) SELECT 1, 1, 'p' || n, '1', 0, 0, 'Failed', 'Prepare', now() - interval '40 days' FROM generate_series(1, 1200) n");

        await Run<SquidDbContext>(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('app_setup_run_clean_up'))");

            await DeleteFinishedAsync();
            (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>().CountAsync())).ShouldBe(1200, "another server is at it");
        });

        (await Run<IAppSetupStore, int>(store => store.DeleteFinishedAsync(1, TimeSpan.FromDays(30), 500, CancellationToken.None))).ShouldBe(500);

        await DeleteFinishedAsync();
        (await ReadAsync(r => r.QueryNoTracking<AppSetupRun>().CountAsync())).ShouldBe(0);
    }

    // Five runs of one app that ended 10 to 50 days ago, one of another app 100 days ago, and one that is not over.
    [Theory]
    [InlineData(null, null, "10 20")]
    [InlineData(RunbookRunRetentionMode.Default, null, "10 20")]
    [InlineData(RunbookRunRetentionMode.Forever, null, "10 20 30 40 50 100")]
    [InlineData(RunbookRunRetentionMode.Days, 35, "10 20 30")]
    [InlineData(RunbookRunRetentionMode.Days, int.MaxValue, "10 20 30 40 50 100")]
    [InlineData(RunbookRunRetentionMode.Runs, 2, "10 20 100")]
    [InlineData(RunbookRunRetentionMode.Runs, 50, "10 20 30 40 50 100")]
    public async Task ASpaceKeepsItsFinishedRuns_AsItChose(RunbookRunRetentionMode? mode, int? quantity, string kept)
    {
        var world = await SetUpAsync();
        var other = await AddAsync(new Squid.Core.Persistence.Entities.Deployments.Space { Name = "Other", Slug = "other", Json = "{}" });

        if (mode is { } chosen) await SetRetentionAsync(world.SpaceId, chosen, quantity);
        await SetRetentionAsync(other.Id, RunbookRunRetentionMode.Forever);

        foreach (var spaceId in new[] { world.SpaceId, other.Id })
        {
            await SqlAsync($"INSERT INTO app_setup_run (space_id, user_id, package_id, version, seen_project_id, seen_deployment_id, status, step, finished_date) SELECT {spaceId}, 1, CASE WHEN n = 100 THEN 'Other' WHEN n % 20 = 0 THEN 'SHOP' ELSE 'shop' END, n::text, 0, 0, 'Failed', 'Prepare', now() - make_interval(days => n) FROM unnest(ARRAY[100, 50, 40, 30, 20, 10]) WITH ORDINALITY x(n, i) ORDER BY i");
            await SqlAsync($"INSERT INTO app_setup_run (space_id, user_id, package_id, version, seen_project_id, seen_deployment_id, status, step, created_date) VALUES ({spaceId}, 1, 'shop', 'open', 0, 0, 'Waiting', 'Verify', now() - interval '1 year')");
        }

        await DeleteFinishedAsync();

        (await KeptAsync(world.SpaceId)).ShouldBe($"{kept} open");
        (await KeptAsync(other.Id)).ShouldBe("10 20 30 40 50 100 open", "every space for itself");
    }

    [Fact]
    public async Task RunsOfASpaceThatIsGone_AreKeptAsTheServerDoes()
    {
        await SqlAsync($"INSERT INTO app_setup_run (space_id, user_id, package_id, version, seen_project_id, seen_deployment_id, status, step, finished_date) SELECT 987654, 1, 'shop', n::text, 0, 0, 'Failed', 'Prepare', now() - make_interval(days => n) FROM unnest(ARRAY[31, 29]) n");

        await DeleteFinishedAsync();

        (await KeptAsync(987654)).ShouldBe("29");
    }

    [Fact]
    public async Task TheRetentionOfASpace_IsItsOwn_AndSavingTheSpaceLeavesItAsItIs()
    {
        var world = await SetUpAsync();
        var other = await AddAsync(new Squid.Core.Persistence.Entities.Deployments.Space { Name = "Other", Slug = "other", Json = "{}" });
        var chosen = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 7);

        (await GetRetentionAsync(world.SpaceId)).ShouldBe(new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Default));
        (await SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Runs, 7)).ShouldBe(chosen);

        await Run<IMediator>(mediator => mediator.SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(new UpdateSpaceCommand { Id = world.SpaceId, Name = "Renamed", Slug = "renamed", Description = "" }));

        (await GetRetentionAsync(world.SpaceId)).ShouldBe(chosen);
        (await GetRetentionAsync(other.Id)).Mode.ShouldBe(RunbookRunRetentionMode.Default);

        var space = await ReadAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Space>(s => s.Id == world.SpaceId).SingleAsync());
        space.Name.ShouldBe("Renamed");
        space.DefaultRunbookRunRetentionPolicy.ShouldBeNull("the setting of runbooks is another one");
    }

    // A shorter period deletes runs, so somebody will ask who chose it.
    [Fact]
    public async Task EveryChangeOfTheRetention_IsInTheHistoryOfTheSpace_WithWhoMadeIt()
    {
        var world = await SetUpAsync();
        var owner = await AddPersonAsync(world.SpaceId, [Permission.SpaceEdit]);

        await SqlAsync($"UPDATE scoped_user_role SET space_id = NULL WHERE team_id IN (SELECT team_id FROM team_member WHERE user_id = {owner.UserId})");     // it is given for the whole system

        await SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Default, person: owner);
        (await RetentionEventsAsync(world.SpaceId)).ShouldBeEmpty("nothing changed");

        await SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Runs, 7, owner);
        await SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Runs, 7, owner);
        await SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Forever, person: owner);

        var recorded = await RetentionEventsAsync(world.SpaceId);
        var changes = recorded.Select(e => JsonSerializer.Deserialize<DocumentEventReferences>(e.ReferencesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Changes.Single());

        changes.Select(c => $"{c.Field} {c.OldValue} -> {c.NewValue}").ShouldBe(["AppRunRetentionPolicy Default -> Runs: 7", "AppRunRetentionPolicy Runs: 7 -> Forever"]);
        recorded.ShouldAllBe(e => e.DocumentId == world.SpaceId && e.UserId == owner.UserId && e.Category == EventCategory.DocumentModified);
    }

    // Saved apart, a change whose trace failed would never get one: sent again, it changes nothing any more.
    [Fact]
    public async Task ARetentionWhoseTraceCannotBeKept_IsNotChanged()
    {
        var world = await SetUpAsync();

        await SqlAsync($"ALTER TABLE event ADD CONSTRAINT no_more_events CHECK (false) NOT VALID");

        try
        {
            await Should.ThrowAsync<DbUpdateException>(() => SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Runs, 7));
        }
        finally
        {
            await SqlAsync($"ALTER TABLE event DROP CONSTRAINT no_more_events");
        }

        (await GetRetentionAsync(world.SpaceId)).Mode.ShouldBe(RunbookRunRetentionMode.Default);
    }

    // The page of the space's name and the one of this setting can be saved at the same moment.
    [Fact]
    public async Task SettingTheRetention_KeepsWhatSomebodyElseJustSavedOfTheSpace()
    {
        var world = await SetUpAsync();

        await Run<SquidDbContext, IAppRunRetentionService>(async (db, retention) =>
        {
            await db.Set<Squid.Core.Persistence.Entities.Deployments.Space>().SingleAsync(s => s.Id == world.SpaceId);     // read before the other one saves
            await SqlAsync($"UPDATE space SET name = 'Renamed' WHERE id = {world.SpaceId}");

            await retention.SetAsync(world.SpaceId, new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Forever), CancellationToken.None);
        });

        (await ReadAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Deployments.Space>(s => s.Id == world.SpaceId).SingleAsync())).Name.ShouldBe("Renamed");
    }

    [Fact]
    public async Task ARetentionThatMakesNoSense_IsRefused_AndChangesNothing()
    {
        var world = await SetUpAsync();

        await Should.ThrowAsync<Exception>(() => SetRetentionAsync(world.SpaceId, RunbookRunRetentionMode.Days, 0));

        (await GetRetentionAsync(world.SpaceId)).Mode.ShouldBe(RunbookRunRetentionMode.Default);
    }

    [Fact]
    public async Task TheRetentionOfASpaceThatIsNotThere_IsNotFound()
    {
        await SetUpAsync();

        await Should.ThrowAsync<SpaceNotFoundException>(() => GetRetentionAsync(987654));
        await Should.ThrowAsync<SpaceNotFoundException>(() => SetRetentionAsync(987654, RunbookRunRetentionMode.Forever));
    }

    // ── Helpers ───────────────────────────────────────────

    private async Task<AppSetupState> PublishedRunAsync(World world)
    {
        var run = await StartAsync(world);

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{state.Run.ResultCode} {state.Run.ResultDetail}");

        return state;
    }

    private async Task<(AppSetupDto Run, Exception Refusal)> TryStartAsync(World world, Person person, string packageId)
    {
        try
        {
            return (await StartAsync(world, person, c => c.PackageId = packageId), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    private async Task<Person> StarterAsync(int setupId) => new((await StateAsync(setupId)).Run.UserId);

    // By its id, and in the list.
    private async Task<(bool ById, bool InList)> SeesAsync(World world, Person person, int setupId)
    {
        var refusal = await Record.ExceptionAsync(() => AsAsync(person, m => m.RequestAsync<GetAppSetupRequest, GetAppSetupResponse>(new GetAppSetupRequest { SpaceId = world.SpaceId, SetupId = setupId })));
        var list = await AsAsync(person, async m => (await m.RequestAsync<ListAppSetupsRequest, ListAppSetupsResponse>(new ListAppSetupsRequest { SpaceId = world.SpaceId, OpenOnly = true })).Data);

        list.TotalCount.ShouldBe(list.Items.Count);

        return (refusal == null, list.Items.Any(run => run.Id == setupId));
    }

    private Task<LiveReading> LiveAsync(int setupId) => Run<IEnumerable<ILiveSource>, LiveReading>(sources => sources.Single(s => s.Kind == LiveTopic.AppSetupKind).ReadAsync($"{setupId}", null, 10, CancellationToken.None));

    private Task<RunbookRunRetentionPolicy> GetRetentionAsync(int spaceId) =>
        Run<IMediator, RunbookRunRetentionPolicy>(async mediator => (await mediator.RequestAsync<GetAppRunRetentionRequest, GetAppRunRetentionResponse>(new GetAppRunRetentionRequest { SpaceId = spaceId })).Data);

    private Task<RunbookRunRetentionPolicy> SetRetentionAsync(int spaceId, RunbookRunRetentionMode mode, int? quantity = null, Person person = null)
    {
        return person == null ? Run<IMediator, RunbookRunRetentionPolicy>(Send) : AsAsync(person, Send);

        async Task<RunbookRunRetentionPolicy> Send(IMediator mediator) => (await mediator.SendAsync<SaveAppRunRetentionCommand, SaveAppRunRetentionResponse>(new SaveAppRunRetentionCommand { SpaceId = spaceId, Mode = mode, Quantity = quantity })).Data;
    }

    private async Task<List<Event>> RetentionEventsAsync(int spaceId) => (await ReadAsync(r => r.QueryNoTracking<Event>(e => e.SpaceId == spaceId).OrderBy(e => e.Id).ToListAsync())).Where(e => e.ReferencesJson.Contains("AppRunRetentionPolicy")).ToList();

    private async Task<string> KeptAsync(int spaceId) => string.Join(' ', await ReadAsync(r => r.QueryNoTracking<AppSetupRun>(run => run.SpaceId == spaceId).OrderBy(run => run.Version.Length).ThenBy(run => run.Version).Select(run => run.Version).ToListAsync()));

    private Task DeleteFinishedAsync() => Run<IMediator>(mediator => mediator.SendAsync<DeleteFinishedAppSetupsCommand, DeleteFinishedAppSetupsResponse>(new DeleteFinishedAppSetupsCommand()));
}
