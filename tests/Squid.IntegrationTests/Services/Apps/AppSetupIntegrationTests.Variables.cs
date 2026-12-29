using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The variables a run gives its app: encrypted while they wait, given once, and gone from the run with every way it can end.</summary>
public partial class AppSetupIntegrationTests
{
    private const string AppPackage = "Acme.Api";
    private const string Secret = "postgres://app:hunter2@db/app";

    private static List<AppVariableModel> TheVariables() => [new() { Name = "DATABASE_URL", Value = Secret }, new() { Name = "SESSION_KEY", Generate = true }];

    private async Task<World> SetUpWithAppAsync()
    {
        var world = await SetUpAsync();

        foreach (var version in new[] { "1.0.0", "1.0.1" }) await PushAsync(world.SpaceId, AppPackage, version, Zip(("Dockerfile", $"FROM busybox\nEXPOSE 8080\nLABEL v={version}\n")));

        return world;
    }

    private Task<AppSetupDto> StartWithVariablesAsync(World world, Person person = null, Action<StartAppSetupCommand> change = null) => StartAsync(world, person, c =>
    {
        (c.PackageId, c.Variables) = (AppPackage, TheVariables());
        change?.Invoke(c);
    });

    private Task<string> StoredWithRunAsync(int runId) => Run<SquidDbContext, string>(db => db.Database.SqlQuery<string>($"SELECT protected_variables AS \"Value\" FROM app_setup_run WHERE id = {runId}").SingleAsync());

    private async Task<Dictionary<string, string>> VariablesOfTheAppAsync(int projectId)
    {
        var project = await ReadAsync(r => r.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync());
        var variables = await Run<IVariableDataProvider, List<Variable>>(v => v.GetVariablesByVariableSetIdAsync(project.VariableSetId, CancellationToken.None));

        return variables.Where(v => v.Name.StartsWith(AppVariableNames.Prefix)).ToDictionary(v => v.Name[AppVariableNames.Prefix.Length..], v => v.Value);
    }

    [Fact]
    public async Task TheVariables_AreEncryptedWhileTheyWait_ReachTheApp_AndAreGoneFromTheRun()
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world);
        var stored = await StoredWithRunAsync(run.Id);

        stored.ShouldStartWith("SQUID_ENCRYPTED");
        foreach (var part in new[] { "hunter2", "DATABASE_URL", "SESSION_KEY" }) stored.ShouldNotContain(part);
        run.HadVariables.ShouldBe(true);
        foreach (var part in new[] { "hunter2", "DATABASE_URL", "SESSION_KEY" }) System.Text.Json.JsonSerializer.Serialize(run).ShouldNotContain(part, Case.Insensitive, "the run's answer says that there were some, never which");

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);
        (await StoredWithRunAsync(run.Id)).ShouldBeNull("published is published: the run needs them no longer");

        var variables = await VariablesOfTheAppAsync(state.Run.ProjectId.Value);
        variables["DATABASE_URL"].ShouldBe(Secret);
        variables["SESSION_KEY"].Length.ShouldBe(64);
    }

    [Fact]
    public async Task ARunWithoutVariables_StoresNothing()
    {
        var world = await SetUpWithAppAsync();

        foreach (var none in new List<AppVariableModel>[] { null, [] })
        {
            var run = await StartWithVariablesAsync(world, change: c => c.Variables = none);

            (await StoredWithRunAsync(run.Id)).ShouldBeNull();
            run.HadVariables.ShouldBe(false);
            await CancelAsync(world, run.Id);
        }
    }

    [Fact]
    public async Task OnlyTakingOneAway_CountsAsVariables()
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world, change: c => c.Variables = [new() { Name = "OLD", Remove = true }]);

        run.HadVariables.ShouldBe(true);
        await CancelAsync(world, run.Id);
        (await ShownAsync(run.Id)).HadVariables.ShouldBe(true);
    }

    // An older server beside this one, or before an upgrade, leaves the column out.
    [Fact]
    public async Task ARunOfAnOlderServer_DoesNotSayWhetherItHadVariables()
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world);

        await SqlAsync($"UPDATE app_setup_run SET had_variables = DEFAULT");

        var shown = await ShownAsync(run.Id);
        shown.HadVariables.ShouldBeNull();
        System.Text.Json.JsonSerializer.Serialize(shown).ShouldNotContain("HadVariables");
    }

    // The publish is done again from the start after some of these: the random key stays the one the app has.
    [Theory]
    [InlineData("taken")]
    [InlineData("publish counted")]
    [InlineData("release made")]
    [InlineData("deployment stored")]
    [InlineData("deployment made")]
    [InlineData("waiting")]
    public async Task AServerThatStops_LeavesTheNextOneTheVariables(string at)
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world);

        await RunQueuedUntilTheServerStopsAsync(at);

        var project = await ReadAsync(r => r.QueryNoTracking<Project>().SingleOrDefaultAsync());
        var before = project == null ? null : (await VariablesOfTheAppAsync(project.Id))["SESSION_KEY"];

        await AnotherServerGoesOnAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);
        (await StoredWithRunAsync(run.Id)).ShouldBeNull();

        var variables = await VariablesOfTheAppAsync(state.Run.ProjectId.Value);
        variables["DATABASE_URL"].ShouldBe(Secret);
        if (before != null) variables["SESSION_KEY"].ShouldBe(before);
    }

    [Theory]
    [InlineData("cancelled", AppSetupStatus.Cancelled, null)]
    [InlineData("superseded", AppSetupStatus.Failed, AppSetupResultCodes.Superseded)]
    [InlineData("expired", AppSetupStatus.Failed, AppSetupResultCodes.Expired)]
    [InlineData("access lost", AppSetupStatus.Failed, AppSetupResultCodes.AccessLost)]
    [InlineData("app deleted", AppSetupStatus.Failed, AppSetupResultCodes.Refused)]
    [InlineData("version deleted", AppSetupStatus.Failed, AppSetupResultCodes.Refused)]
    [InlineData("interrupted", AppSetupStatus.Failed, AppSetupResultCodes.Interrupted)]
    [InlineData("interrupted while publishing", AppSetupStatus.Failed, AppSetupResultCodes.Interrupted)]
    public async Task HoweverARunEnds_ItsVariablesAreGone(string how, AppSetupStatus status, string code)
    {
        var world = await SetUpWithAppAsync();
        var app = await PublishAppAsync(world, world.Owner, "1.0.0");
        var run = await StartWithVariablesAsync(world, change: c => (c.ProjectId, c.Version) = (app.ProjectId, "1.0.1"));
        (await StoredWithRunAsync(run.Id)).ShouldNotBeNull();

        if (how == "cancelled") await CancelAsync(world, run.Id);
        if (how == "superseded") await PublishAppAsync(world, await AddPersonAsync(world.SpaceId), "1.0.1", app.ProjectId);
        if (how == "expired") await SqlAsync($"UPDATE app_setup_run SET created_date = now() - interval '25 hours'");
        if (how == "access lost") await SqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {world.Owner.UserId}");
        if (how == "app deleted") await SqlAsync($"DELETE FROM project WHERE id = {app.ProjectId}");
        if (how == "version deleted") await SqlAsync($"DELETE FROM builtin_package WHERE version = '1.0.1'");

        if (how.StartsWith("interrupted"))
        {
            await RunQueuedUntilTheServerStopsAsync(how == "interrupted" ? "taken" : "publish counted");
            Server.StartAgain();
            await SqlAsync($"UPDATE app_setup_run SET failures = 3, lease_until = now() - interval '1 second'");
            await SweepAsync();
        }

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((status, code), state.Run.ResultDetail);
        state.Run.FinishedDate.ShouldNotBeNull();
        (await StoredWithRunAsync(run.Id)).ShouldBeNull();
        (await ShownAsync(run.Id)).HadVariables.ShouldBe(true);
    }

    // The real statements, whichever there are: one added later that ends a run and keeps its variables fails here.
    [Fact]
    public void EveryStatementThatEndsARun_EmptiesItsVariables()
    {
        var source = Directory.GetFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText).Where(text => text.Contains("app_setup_run")).ToList();
        var statements = source.SelectMany(text => Regex.Matches(text, @"UPDATE app_setup_run\b[^;]*").Select(m => m.Value)).ToList();
        var ending = statements.Where(s => s.Contains("finished_date = now()") || s.Contains("status = 'Waiting', step")).ToList();

        ending.Count.ShouldBe(4, "waiting, finishing, cancelling and ending what was interrupted; a new one belongs into this test and into HoweverARunEnds_ItsVariablesAreGone");
        ending.ShouldAllBe(s => s.Contains("protected_variables = NULL"));
        ending.Where(s => !s.Contains("protected_access_token = NULL")).ShouldHaveSingleItem("only a run that waits empties it in the same transaction instead, after the app has got it").ShouldContain("status = 'Waiting'");
    }

    private static string RepositoryRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (!Directory.Exists(Path.Combine(folder.FullName, "src", "Squid.Core"))) folder = folder.Parent;

        return folder.FullName;
    }

    // ── Never without them ────────────────────────────────

    [Theory]
    [InlineData("SQUID_ENCRYPTED_V2:AAAA")]
    [InlineData("not encrypted at all")]
    [InlineData("null")]
    public async Task VariablesThatCannotBeRead_EndTheRun_AndNothingIsPublished(string broken)
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world);
        await SqlAsync($"UPDATE app_setup_run SET protected_variables = {broken}");

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Refused));
        state.Run.ResultDetail.ShouldBe("Squid can no longer read the variables given with this publish, so nothing was published. Publish again and give them again.");
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    [Fact]
    public async Task OnlyTheHolderOfARun_ReadsItsVariables()
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world);

        await Run<IAppSetupStore>(async store =>
        {
            (await store.ReadVariablesAsync(run.Id, 0, CancellationToken.None)).IsHeld.ShouldBeFalse("nobody took it yet");

            var claim = (await store.ClaimAsync(run.Id, "a", TimeSpan.FromMinutes(1), 3, CancellationToken.None)).Value;

            (await store.ReadVariablesAsync(run.Id, claim + 1, CancellationToken.None)).ShouldBe((false, null));
            (await store.ReadVariablesAsync(run.Id, claim, CancellationToken.None)).Value.ShouldStartWith("SQUID_ENCRYPTED");
        });
    }

    // ── What is refused ───────────────────────────────────

    [Fact]
    public async Task WhatCanBeSaidAtOnce_IsSaidToWhoeverStartsIt_AndThereIsNoRun()
    {
        var world = await SetUpWithAppAsync();

        foreach (var wrong in new List<AppVariableModel>[] { [new() { Name = "A B", Value = "1" }], [new() { Name = "A", Value = "1" }, new() { Name = "a", Value = "2" }], [.. Enumerable.Range(0, 12).Select(i => new AppVariableModel { Name = $"A{i}", Value = new string('x', 90_000) })] })
            await Should.ThrowAsync<RecipeInputInvalidException>(() => StartWithVariablesAsync(world, change: c => c.Variables = wrong));

        (await ReadAsync(r => r.QueryNoTracking<Squid.Core.Persistence.Entities.Apps.AppSetupRun>().CountAsync())).ShouldBe(0);
    }

    [Fact]
    public async Task ARunThatFailsForAVariable_DoesNotSayWhichOne()
    {
        var world = await SetUpWithAppAsync();
        var run = await StartWithVariablesAsync(world, change: c => c.Variables = [new AppVariableModel { Name = "STRIPE_KEY" }]);

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.ResultCode.ShouldBe(AppSetupResultCodes.Refused);
        state.Run.ResultDetail.ShouldStartWith("The variables given with this publish do not fit");
        state.Run.ResultDetail.ShouldNotContain("STRIPE_KEY");
        state.Attempt.ResultDetail.ShouldNotContain("STRIPE_KEY");
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    // The right is the one of the moment they are used: the owner's role was there when the run was started.
    [Fact]
    public async Task WhoMayNoLongerChangeTheVariables_WhenTheRunPublishes_IsRefused()
    {
        var world = await SetUpWithAppAsync();
        var app = await PublishAppAsync(world, world.Owner, "1.0.0");
        var run = await StartWithVariablesAsync(world, change: c => (c.ProjectId, c.Version) = (app.ProjectId, "1.0.1"));

        await SqlAsync($"DELETE FROM scoped_user_role WHERE user_id = {world.Owner.UserId}");
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.AccessLost));
        (await StoredWithRunAsync(run.Id)).ShouldBeNull();
        (await VariablesOfTheAppAsync(app.ProjectId)).ShouldBeEmpty();
    }

    private Task<PublishAppResponseData> PublishAppAsync(World world, Person person, string version, int? projectId = null) =>
        AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, Name = "Api", MachineId = world.MachineId, PackageId = AppPackage, Version = version })).Data);
}
