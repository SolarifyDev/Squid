using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Events;
using Squid.Message.Models.Publishing;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>What Squid repairs by itself after a publish failed, and above all where it stops: starting a run approves up to five publishes of one file to one place within an hour, with nothing changed but the port inside the container.</summary>
public partial class AppSetupIntegrationTests
{
    // Of the server the run names, unless a test says another.
    private static PublishOutcome ListensOn(string port, bool isOnly = true, string code = PublishFailureCodes.PortMismatch, int? asked = null) => new() { FailureCode = code, FailureDetail = port, IsOnlyPort = isOnly, AskedPort = asked };

    private async Task<(World World, AppSetupState State)> PublishedAppRunAsync(Action<StartAppSetupCommand> change = null, World world = null)
    {
        world ??= await SetUpWithAppAsync();
        var run = await StartAsync(world, change: c =>
        {
            c.PackageId = AppPackage;
            change?.Invoke(c);
        });

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);

        return (world, state);
    }

    // The deployment ends as the server's script reports it.
    private Task FailAsync(AppSetupState state, params PublishOutcome[] outcomes) => EndAsync(state, "Failed", outcomes);

    private async Task EndAsync(AppSetupState state, string taskState, PublishOutcome[] outcomes)
    {
        var taskId = state.Attempt.TaskId.Value;
        foreach (var outcome in outcomes.Where(o => o.MachineId == 0)) outcome.MachineId = state.Run.MachineId.Value;

        var json = outcomes.Aggregate((string)null, PublishOutcomeJson.With);

        await Run<IRepository>(r => r.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.JSON, json), CancellationToken.None));
        await EndTaskAsync(taskId, taskState);
    }

    // Reads how the deployment ended, and publishes again when that queued it.
    private async Task GoOnAsync()
    {
        await RunQueuedAsync();
        await RunQueuedAsync();
    }

    private const int OtherMachine = 987654;

    private Task PlaceAsync(AppSetupState state, params int[] machineIds)
    {
        var json = JsonSerializer.Serialize(new DeploymentRequestPayload { SpecificMachineIds = [.. machineIds] });

        return Run<IRepository>(r => r.ExecuteUpdateAsync<Deployment>(d => d.Id == state.Attempt.DeploymentId, x => x.SetProperty(d => d.Json, json), CancellationToken.None));
    }

    private async Task<string> InputAsync(AppSetupState state, string name)
    {
        var project = await ReadAsync(r => r.QueryNoTracking<Project>(p => p.Id == state.Run.ProjectId).SingleAsync());
        var deployment = await ReadAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == state.Attempt.DeploymentId).SingleAsync());

        return await Run<IPublishedProjectDataProvider, string>(p => p.FindEnvironmentVariableValueAsync(project.VariableSetId, PlanInputVariables.Name(name), deployment.EnvironmentId, CancellationToken.None));
    }

    [Theory]
    [InlineData(null, "8080")]     // what the Dockerfile says
    [InlineData(9000, "9000")]     // what the person typed
    public async Task AnAppThatListensOnAnotherPort_IsPublishedAgainWithThatOne_AndTheRunSaysBoth(int? typed, string from)
    {
        var (world, first) = await PublishedAppRunAsync(c => c.ContainerPort = typed);
        var hostPort = await InputAsync(first, PlanInputNames.HostPort);

        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        (second.Run.Status, second.Run.Step, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify, 2), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        second.Attempt.DeploymentId.ShouldNotBe(first.Attempt.DeploymentId);
        (await MadeAsync()).ShouldBe(new Made(1, 1, 2, 2), "the same release, deployed again");
        (await InputAsync(second, PlanInputNames.ContainerPort)).ShouldBe("3000");
        (await InputAsync(second, PlanInputNames.HostPort)).ShouldBe(hostPort, "where the app is reached stays");

        var deployments = await ReadAsync(r => r.QueryNoTracking<Deployment>().OrderBy(d => d.Id).ToListAsync());
        deployments.Select(d => (d.ReleaseId, d.EnvironmentId, d.Json, d.DeployedBy)).Distinct().Count().ShouldBe(1, "the same file to the same server and environment, as the same person");

        var shown = AppSetupProjection.Describe(second);
        shown.Repairs.Select(r => (r.Code, r.Changed, r.From, r.To)).ShouldBe([(PublishFailureCodes.PortMismatch, "container_port", from, "3000")]);
        (shown.ResultCode, shown.ResultDetail, shown.TaskId).ShouldBe((null, null, second.Attempt.TaskId), "it goes on, so there is no result yet");

        var trace = (await TracesAsync(second.Run.ProjectId.Value)).ShouldHaveSingleItem();
        var changes = JsonSerializer.Deserialize<DocumentEventReferences>(trace.ReferencesJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Changes;
        changes.Select(c => $"{c.Field}: {c.OldValue} -> {c.NewValue}").ShouldBe([$"ContainerPort: {from} -> 3000", $"ChangedBySquidBecause:  -> port_mismatch, version 1.0.0, publish 2 of at most 5, started by user {world.Owner.UserId}"]);

        await EndTaskAsync(second.Attempt.TaskId.Value, "Success");
        await RunQueuedAsync();

        var over = AppSetupProjection.Describe(await StateAsync(first.Run.Id));
        (over.Status, over.ResultCode, over.ResultDetail, over.Repairs.Count).ShouldBe((AppSetupStatus.Succeeded, null, null, 1));
    }

    [Fact]
    public async Task ARunThatRepairedNothing_SaysNothingOfRepairs()
    {
        var (_, state) = await PublishedAppRunAsync();

        JsonSerializer.Serialize(AppSetupProjection.Describe(state)).ShouldNotContain("Repairs");
        JsonSerializer.Serialize(new PublishOutcome { FailureCode = "no_answer" }).ShouldSatisfyAllConditions(j => j.ShouldNotContain("IsOnlyPort", Case.Sensitive, "what is stored with a task stays as it was"), j => j.ShouldNotContain("AskedPort"));
    }

    // Each of these ends the run as it always did, with the reason of the publish.
    [Theory]
    [InlineData("the app has another port open too")]
    [InlineData("another reason")]
    [InlineData("no port")]
    [InlineData("a port that is none")]
    [InlineData("the port it was asked on")]
    [InlineData("two servers that do not agree")]
    [InlineData("two servers that asked on different ports")]
    [InlineData("one of two servers has it")]
    [InlineData("one of two servers said nothing")]
    [InlineData("it went to whichever server has the role")]
    [InlineData("a run of an older server")]
    [InlineData("a file that is not known")]
    [InlineData("an hour later")]
    [InlineData("a protected environment")]
    [InlineData("the environment is gone")]
    [InlineData("somebody else published")]
    [InlineData("they published on another page themselves")]
    [InlineData("a recipe that takes no port")]
    [InlineData("a deployment that ran out of time")]
    public async Task WhatWasNotApproved_OrIsNotCertain_IsNotRepaired(string what)
    {
        var (world, state) = await PublishedAppRunAsync();
        var outcomes = what switch
        {
            "the app has another port open too" => [ListensOn("3000", isOnly: false)],
            "another reason" => [ListensOn("3000", code: PublishFailureCodes.NoAnswer)],
            "no port" => [ListensOn(null)],
            "a port that is none" => [ListensOn("70000")],
            "the port it was asked on" => [ListensOn("8080")],
            "two servers that do not agree" => [ListensOn("3000"), new() { MachineId = OtherMachine, FailureCode = PublishFailureCodes.PortMismatch, FailureDetail = "4000", IsOnlyPort = true }],
            "two servers that asked on different ports" => [ListensOn("3000", asked: 8080), new() { MachineId = OtherMachine, FailureCode = PublishFailureCodes.PortMismatch, FailureDetail = "3000", IsOnlyPort = true, AskedPort = 8081 }],
            "one of two servers has it" => [ListensOn("3000"), new() { MachineId = OtherMachine, Port = 20000 }],
            _ => new[] { ListensOn("3000") }
        };

        if (what.Contains("two servers")) await PlaceAsync(state, state.Run.MachineId.Value, OtherMachine);
        if (what == "it went to whichever server has the role") await PlaceAsync(state);
        if (what == "a run of an older server") await SqlAsync($"UPDATE app_setup_run SET max_publishes = NULL, approved_until = NULL");
        if (what == "a file that is not known") await SqlAsync($"UPDATE app_setup_run SET package_sha256 = NULL");
        if (what == "an hour later") await SqlAsync($"UPDATE app_setup_run SET approved_until = approved_until - interval '61 minutes'");
        if (what == "a protected environment") await SqlAsync($"UPDATE environment SET is_protected = true");
        if (what == "the environment is gone") await SqlAsync($"UPDATE deployment SET environment_id = 987654");
        if (what == "somebody else published") await PublishAppVersionAsync(world, await AddPersonAsync(world.SpaceId), "1.0.1", state.Run.ProjectId);
        if (what == "they published on another page themselves") await PublishAppVersionAsync(world, world.Owner, "1.0.1", state.Run.ProjectId);
        if (what == "a recipe that takes no port") await SqlAsync($"UPDATE project SET json = replace(json, 'dockerfile', 'static-site')");

        var before = await MadeAsync();
        await EndAsync(state, what == "a deployment that ran out of time" ? "TimedOut" : "Failed", outcomes);
        await GoOnAsync();

        var over = await StateAsync(state.Run.Id);
        (over.Run.Status, over.Run.ResultCode, over.Run.ResultDetail).ShouldBe((AppSetupStatus.Failed, outcomes[0].FailureCode, outcomes[0].FailureDetail));
        (await MadeAsync()).ShouldBe(before);
        over.Attempts.Count.ShouldBe(1);
        AppSetupProjection.Describe(over).Repairs.ShouldBeNull();
    }

    // The boundary holds up to the last moment: these happen after the repair was decided, just before the second publish.
    [Theory]
    [InlineData("an hour later", AppSetupStatus.Failed, PublishFailureCodes.PortMismatch)]
    [InlineData("the environment was protected", AppSetupStatus.Failed, PublishFailureCodes.PortMismatch)]
    [InlineData("the file is not known any more", AppSetupStatus.Failed, PublishFailureCodes.PortMismatch)]
    [InlineData("all its publishes are used", AppSetupStatus.Failed, PublishFailureCodes.PortMismatch)]
    [InlineData("cancelled", AppSetupStatus.Cancelled, null)]
    [InlineData("their role was taken away", AppSetupStatus.Failed, AppSetupResultCodes.AccessLost)]
    [InlineData("the file was replaced", AppSetupStatus.Failed, AppSetupResultCodes.Refused)]
    [InlineData("somebody else published", AppSetupStatus.Failed, AppSetupResultCodes.Superseded)]
    [InlineData("somebody else published a moment later", AppSetupStatus.Failed, AppSetupResultCodes.Superseded)]
    public async Task WhatChangesBetweenTheTwoPublishes_StopsTheSecond(string what, AppSetupStatus status, string code)
    {
        var (world, state) = await PublishedAppRunAsync();
        var other = await AddPersonAsync(world.SpaceId);
        Made before = null;

        Server.Meanwhile = (what == "somebody else published a moment later" ? "publish counted" : what == "somebody else published" ? "repaired" : "before the publish is counted", async _ =>
        {
            if (what == "an hour later") await SqlAsync($"UPDATE app_setup_run SET approved_until = approved_until - interval '61 minutes'");
            if (what == "the environment was protected") await SqlAsync($"UPDATE environment SET is_protected = true");
            if (what == "the file is not known any more") await SqlAsync($"UPDATE app_setup_run SET package_sha256 = NULL");
            if (what == "all its publishes are used") await SqlAsync($"UPDATE app_setup_run SET max_publishes = 1");
            if (what == "cancelled") (await CancelAsync(world, state.Run.Id)).Status.ShouldBe(AppSetupStatus.Cancelled);
            if (what == "their role was taken away") await SqlAsync($"DELETE FROM scoped_user_role WHERE user_id = {world.Owner.UserId} OR team_id IN (SELECT team_id FROM team_member WHERE user_id = {world.Owner.UserId})");
            if (what == "the file was replaced") await SqlAsync($"UPDATE builtin_package SET sha256 = 'another' WHERE version = '1.0.0'");
            if (what.StartsWith("somebody else published")) await PublishAppVersionAsync(world, other, "1.0.1", state.Run.ProjectId);

            before = await MadeAsync();
        });

        await FailAsync(state, ListensOn("3000"));
        await GoOnAsync();

        before.ShouldNotBeNull("the point was never reached");
        var over = await StateAsync(state.Run.Id);
        (over.Run.Status, over.Run.ResultCode).ShouldBe((status, code), over.Run.ResultDetail);
        (await MadeAsync()).ShouldBe(before, "nothing is published a second time, and nothing over what somebody else did");
        if (code == AppSetupResultCodes.Superseded) AppSetupProjection.Describe(over).Help.ShouldBeNull("the publish that overtook it is newer, and only the newest has help");
        over.Attempts.ShouldAllBe(a => a.FinishedDate != null);
        AppSetupProjection.Describe(over).Repairs.ShouldBeNull("nothing was changed after all");
        (await TracesAsync(state.Run.ProjectId.Value)).ShouldBeEmpty("the history names no change that did not happen");
        if (code == PublishFailureCodes.PortMismatch) over.Run.ResultDetail.ShouldBe("3000");
        if (code != AppSetupResultCodes.AccessLost && code != AppSetupResultCodes.Superseded) (await InputAsync(state, PlanInputNames.ContainerPort)).ShouldBeNull("the setting of the app is not changed by a publish that did not happen");
    }

    [Fact]
    public async Task ARunWaitingToPublishAgain_CanBeCancelled_LikeOneThatPublishedNothing()
    {
        var (world, state) = await PublishedAppRunAsync();

        await FailAsync(state, ListensOn("3000"));
        await RunQueuedAsync();

        var between = AppSetupProjection.Describe(await StateAsync(state.Run.Id));
        (between.Status, between.Step, between.TaskId, between.Repairs.Count).ShouldBe((AppSetupStatus.Queued, AppSetupStep.Prepare, null, 1));
        Describe(between.Items).ShouldBe("prepare Active [cancel], deploy Pending []");

        (await CancelAsync(world, state.Run.Id)).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(AppSetupStatus.Cancelled), r => r.ResultCode.ShouldBeNull());
        await RunQueuedAsync();
        (await MadeAsync()).ShouldBe(new Made(1, 1, 1, 1));
    }

    // The same answer twice ends it at once; new answers end it at the fifth. What is shown then is the last reason.
    [Theory]
    [InlineData("3000 3000", 2, "3000")]
    [InlineData("3000 8080 3000", 3, "3000")]
    [InlineData("3001 3002 3003 3004 3005 3006", 5, "3005")]
    public async Task RepairsThatDoNotHelp_ComeToAnEnd(string answers, int publishes, string last)
    {
        var (_, state) = await PublishedAppRunAsync();

        foreach (var port in answers.Split(' ').Take(publishes))
        {
            await FailAsync(state, ListensOn(port));
            await GoOnAsync();

            state = await StateAsync(state.Run.Id);
        }

        (state.Run.Status, state.Run.ResultCode, state.Run.ResultDetail).ShouldBe((AppSetupStatus.Failed, PublishFailureCodes.PortMismatch, last));
        (await MadeAsync()).ShouldBe(new Made(1, 1, publishes, publishes));
        state.Attempts.Select(a => a.Number).ShouldBe(Enumerable.Range(1, publishes));
    }

    [Theory]
    [InlineData("before the repair")]
    [InlineData("repaired")]
    [InlineData("before the publish is counted")]
    [InlineData("publish counted")]
    [InlineData("deployment stored")]
    [InlineData("deployment made")]
    [InlineData("waiting")]
    public async Task AServerThatStopsBetweenTheTwoPublishes_LeavesExactlyTwo(string at)
    {
        var (_, state) = await PublishedAppRunAsync();

        await FailAsync(state, ListensOn("3000"));
        if (!at.Contains("repair")) await RunQueuedAsync();
        await RunQueuedUntilTheServerStopsAsync(at);

        // Time goes by before another server comes: what was made already is still followed.
        if (at is "deployment stored" or "deployment made") await SqlAsync($"UPDATE app_setup_run SET approved_until = now() - interval '1 minute'");

        await AnotherServerGoesOnAsync();
        await RunQueuedAsync();

        var second = await StateAsync(state.Run.Id);
        (second.Run.Status, second.Run.Step, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify, 2), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await MadeAsync()).ShouldBe(new Made(1, 1, 2, 2), at);
        (await TracesAsync(state.Run.ProjectId.Value)).ShouldNotBeEmpty("never lost, whenever a server stops");
        second.Attempt.DeploymentId.ShouldNotBe(state.Attempt.DeploymentId);

        await EndTaskAsync(second.Attempt.TaskId.Value, "Success");
        await RunQueuedAsync();
        (await StateAsync(state.Run.Id)).Run.Status.ShouldBe(AppSetupStatus.Succeeded);
    }

    [Fact]
    public async Task ManyServersAtOnce_RepairAndPublishAgainOnce()
    {
        var (_, state) = await PublishedAppRunAsync();

        await FailAsync(state, ListensOn("3000"));

        foreach (var _ in Enumerable.Range(0, 3)) await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => AdvanceAsync(state.Run.Id))));

        var second = await StateAsync(state.Run.Id);
        (second.Run.Status, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, 2), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await MadeAsync()).ShouldBe(new Made(1, 1, 2, 2));
    }

    // They are gone from the run by then. The app has them, so the second publish needs none of them.
    [Fact]
    public async Task TheSecondPublish_KeepsTheVariablesOfTheFirst_WithoutHavingThem()
    {
        var (_, state) = await PublishedAppRunAsync(c => c.Variables = TheVariables());
        var given = await VariablesOfTheAppAsync(state.Run.ProjectId.Value);

        (await StoredWithRunAsync(state.Run.Id)).ShouldBeNull();
        await FailAsync(state, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(state.Run.Id);
        (second.Run.Status, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, 2), second.Run.ResultDetail);
        (await VariablesOfTheAppAsync(state.Run.ProjectId.Value)).ShouldBe(given);
        given["DATABASE_URL"].ShouldBe(Secret);
    }

    // Published by hand while the repair waits, that deployment has whatever they gave it. Squid does not take it for its own, whatever port it has, unless its own publish was begun and it has the port Squid was changing to.
    [Theory]
    [InlineData(null, "waiting")]
    [InlineData(null, "an hour later")]
    [InlineData(4000, "waiting")]
    [InlineData(3000, "waiting")]
    [InlineData(null, "begun by a server that stopped")]
    [InlineData(4000, "begun by a server that stopped")]
    public async Task TheirOwnPublishInBetween_IsNeverShownAsWhatSquidChanged(int? port, string when)
    {
        var (world, state) = await PublishedAppRunAsync();

        await FailAsync(state, ListensOn("3000"));
        await RunQueuedAsync();
        if (when.StartsWith("begun"))
        {
            await RunQueuedUntilTheServerStopsAsync("publish counted");
            Server.StartAgain();
        }

        await PublishAppVersionAsync(world, world.Owner, "1.0.0", state.Run.ProjectId, port);
        if (when.StartsWith("begun")) await AnotherServerGoesOnAsync();
        if (when == "an hour later") await SqlAsync($"UPDATE app_setup_run SET approved_until = now() - interval '1 minute'");
        await RunQueuedAsync();

        var after = await StateAsync(state.Run.Id);
        (after.Run.Status, after.Run.ResultCode, after.Run.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Superseded, "1.0.0"));
        (await MadeAsync()).ShouldBe(new Made(1, 1, 2, 2), "theirs is the second, and there is no third");
        AppSetupProjection.Describe(after).ShouldSatisfyAllConditions(d => d.Repairs.ShouldBeNull(), d => d.Help.ShouldBeNull("the publish that overtook it is newer, and only the newest has help"));
        (await TracesAsync(state.Run.ProjectId.Value)).ShouldBeEmpty();
        (await InputAsync(state, PlanInputNames.ContainerPort)).ShouldBe(port?.ToString());
    }

    // A server that lost the run still stores its deployment while the next one is publishing: that is the run's own, so it is followed and not taken for somebody else's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeploymentOfTheRunThatComesLate_IsFollowed(bool isRepair)
    {
        var (world, state) = await PublishedAppRunAsync();
        var runId = state.Run.Id;

        if (isRepair)
        {
            await FailAsync(state, ListensOn("3000"));
            await RunQueuedAsync();
        }
        else
        {
            await EndTaskAsync(state.Attempt.TaskId.Value, "Success");
            await RunQueuedAsync();
            runId = (await StartAsync(world, change: c => (c.ProjectId, c.PackageId, c.Version) = (state.Run.ProjectId, AppPackage, "1.0.1"))).Id;
        }

        Server.Meanwhile = ("publish counted", _ => PublishAppVersionAsync(world, world.Owner, isRepair ? "1.0.0" : "1.0.1", state.Run.ProjectId, isRepair ? 3000 : null));
        await RunQueuedAsync();

        var after = await StateAsync(runId);
        (after.Run.Status, after.Run.Step).ShouldBe((AppSetupStatus.Waiting, AppSetupStep.Verify), $"{after.Run.ResultCode} {after.Run.ResultDetail}");
        after.Attempt.DeploymentId.ShouldBe(await ReadAsync(r => r.QueryNoTracking<Deployment>().MaxAsync(d => (int?)d.Id)));
        (await MadeAsync()).ShouldBe(new Made(1, isRepair ? 1 : 2, 2, 2));
        (await TracesAsync(state.Run.ProjectId.Value)).Count.ShouldBe(isRepair ? 1 : 0);
    }

    // What a person added, a database migration for example, ran once with their publish. It is not run again unasked.
    [Theory]
    [InlineData("a step", false)]
    [InlineData("an action in a step of publishing", false)]
    [InlineData("a step that is switched off", true)]
    [InlineData("an action that is switched off", true)]
    public async Task AnAppWithStepsOfAPerson_IsNotPublishedAgainByItself(string what, bool isRepaired)
    {
        var world = await SetUpWithAppAsync();
        var app = await PublishAppVersionAsync(world, world.Owner, "1.0.0", null);
        await AddByHandAsync(app.ProjectId, isAction: what.StartsWith("an action"), isOff: what.EndsWith("switched off"));
        var (_, state) = await PublishedAppRunAsync(c => (c.ProjectId, c.Version, c.MachineId) = (app.ProjectId, "1.0.1", world.MachineId), world);

        await FailAsync(state, ListensOn("3000"));
        await GoOnAsync();

        var after = await StateAsync(state.Run.Id);
        if (isRepaired) (after.Run.Status, after.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, 2), $"{after.Run.ResultCode} {after.Run.ResultDetail}");
        else (after.Run.Status, after.Run.ResultCode, after.Run.ResultDetail, after.Attempt.Number).ShouldBe((AppSetupStatus.Failed, PublishFailureCodes.PortMismatch, "3000", 1));
        (await MadeAsync()).ShouldBe(new Made(1, 2, isRepaired ? 3 : 2, isRepaired ? 3 : 2));
    }

    private Task AddByHandAsync(int projectId, bool isAction, bool isOff) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var processId = await repository.QueryNoTracking<Project>(p => p.Id == projectId).Select(p => p.DeploymentProcessId).SingleAsync();
        var step = await repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == processId).OrderByDescending(s => s.StepOrder).FirstAsync();

        if (!isAction)
        {
            step = new DeploymentStep { ProcessId = processId, StepOrder = 50, Name = "Migrate", StepType = "Action", Condition = "Success", IsDisabled = isOff };
            await repository.InsertAsync(step);
            await unitOfWork.SaveChangesAsync();
        }

        await repository.InsertAsync(new DeploymentAction { StepId = step.Id, ActionOrder = 9, Name = "Migrate", ActionType = "Squid.Script", IsDisabled = isAction && isOff });
        await unitOfWork.SaveChangesAsync();
    });

    private async Task<List<Event>> TracesAsync(int projectId) => (await ReadAsync(r => r.QueryNoTracking<Event>(e => e.DocumentId == projectId).ToListAsync())).Where(e => e.ReferencesJson.Contains("ChangedBySquidBecause")).ToList();

    // The number is only compared with the app's own deployments, so it tells nobody anything of another app.
    [Theory]
    [InlineData("its own newest", true)]
    [InlineData("another app's, newer", true)]
    [InlineData("a huge one", true)]
    [InlineData("another app's, older", false)]
    [InlineData("zero", false)]
    [InlineData("a negative one", false)]
    public async Task TheDeploymentACallerKnowsOf_IsAnyNumber_HeldAgainstTheAppsOwn(string what, bool isPublished)
    {
        var world = await SetUpWithAppAsync();
        foreach (var other in new[] { "Older", "Newer" }) await PushAsync(world.SpaceId, other, "7.7.7", Zip(("Dockerfile", $"FROM busybox\nEXPOSE 8080\nLABEL n={other}\n")));

        var older = await PublishAsync("Older", "7.7.7");
        var app = await PublishAsync(AppPackage, "1.0.0");
        var newer = await PublishAsync("Newer", "7.7.7");
        var seen = what switch { "its own newest" => app.DeploymentId, "another app's, newer" => newer.DeploymentId, "a huge one" => int.MaxValue, "another app's, older" => older.DeploymentId, "zero" => 0, _ => int.MinValue };
        var before = await MadeAsync();

        var refusal = await Record.ExceptionAsync(() => PublishAsync(AppPackage, "1.0.1", c => (c.ProjectId, c.Name, c.MachineId, c.SeenDeploymentId) = (app.ProjectId, null, null, seen)));

        if (isPublished) refusal.ShouldBeNull();
        else refusal.ShouldBeOfType<AppPublishedMeanwhileException>().Version.ShouldBe("1.0.0");
        (await MadeAsync()).ShouldBe(isPublished ? before with { Releases = before.Releases + 1, Deployments = before.Deployments + 1, Tasks = before.Tasks + 1 } : before);

        Task<PublishAppResponseData> PublishAsync(string package, string version, Action<PublishAppCommand> change = null)
        {
            var command = new PublishAppCommand { SpaceId = world.SpaceId, Name = package, MachineId = world.MachineId, PackageId = package, Version = version };
            change?.Invoke(command);

            return AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data);
        }
    }

    private Task<PublishAppResponseData> PublishAppVersionAsync(World world, Person person, string version, int? projectId, int? port = null) =>
        AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, Name = projectId == null ? "Shop" : null, MachineId = projectId == null ? world.MachineId : null, PackageId = AppPackage, Version = version, ContainerPort = port })).Data);
}
