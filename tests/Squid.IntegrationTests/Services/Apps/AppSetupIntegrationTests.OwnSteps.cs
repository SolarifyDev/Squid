using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Plans;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Apps;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>Steps of an app that somebody changed in Deploy: only a person lets Squid replace them, whichever way a version is published, and a run does what was said when it was started.</summary>
public partial class AppSetupIntegrationTests
{
    private const string Mine = "\necho mine";

    // An app that is online, whose steps somebody changed, and whose next version Squid would make new ones for.
    private async Task<(World World, int ProjectId)> SetUpWithChangedStepsAsync()
    {
        var world = await SetUpAsync();
        var app = await PublishDirectlyAsync(world, world.Owner, "1.0.0");

        await SqlAsync($"UPDATE project SET json = replace(replace(json, substring(json from '\"planHash\":\"([0-9a-f]+)\"'), 'older'), 'stepsHash', 'none') WHERE id = {app.ProjectId}");
        await ChangeTheScriptAsync(Mine);

        return (world, app.ProjectId);
    }

    private Task ChangeTheScriptAsync(string added) => SqlAsync($"UPDATE deployment_action_property SET property_value = property_value || {added} WHERE property_name = {SpecialVariables.Action.ScriptBody}");

    private Task<bool> IsMineThereAsync() => ReadAsync(r => r.QueryNoTracking<DeploymentActionProperty>(p => p.PropertyName == SpecialVariables.Action.ScriptBody && p.PropertyValue.Contains("echo mine")).AnyAsync());

    private Task<AppStepsDto> StepsAsync(World world, int projectId, Person person = null) => AsAsync(person ?? world.Owner, async mediator => (await mediator.RequestAsync<GetAppStepsRequest, GetAppStepsResponse>(new GetAppStepsRequest { SpaceId = world.SpaceId, ProjectId = projectId })).Data);

    private async Task<Person> ReaderOfStepsAsync(World world) => await AddPersonAsync(world.SpaceId, [.. WhatAPublisherHolds, Permission.ProcessView]);

    [Fact]
    public async Task ARunThatWouldReplaceThem_EndsWithTheirNames_AndGoesOnOnceAPersonSaysSo()
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await ReaderOfStepsAsync(world);

        await StartAsync(world, person, c => (c.ProjectId, c.Version) = (projectId, "1.0.1"));
        await RunQueuedAsync();

        var refused = await LastRunAsync();
        (refused.Status, refused.ResultCode, refused.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.StepsChangedByHand, "Deploy package, Serve site"));
        (await IsMineThereAsync()).ShouldBeTrue();

        var shown = await StepsAsync(world, projectId, person);
        await StartAsync(world, person, c => (c.ProjectId, c.Version, c.Steps, c.StepsSha256) = (projectId, "1.0.1", PublishStepsAnswers.Replace, shown.Sha256));
        await RunQueuedAsync();

        var agreed = await LastRunAsync();
        agreed.Status.ShouldBe(AppSetupStatus.Waiting, $"{agreed.ResultCode} {agreed.ResultDetail}");
        (await IsMineThereAsync()).ShouldBeFalse();
        (await StepsAsync(world, projectId, person)).Changed.ShouldBeFalse();
    }

    [Theory]
    [InlineData(PublishStepsAnswers.Keep, true)]
    [InlineData(PublishStepsAnswers.Replace, false)]
    public async Task AKey_MayKeepThem_AndNeverReplaceThem(string answer, bool isAllowed)
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await ReaderOfStepsAsync(world);
        var key = await WithKeyAsync(person);
        var sha = (await StepsAsync(world, projectId, person)).Sha256;
        var before = await CountAsync<AppSetupRun>();

        Task PublishAsync() => AsAsync(key, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, PackageId = PackageId, Version = "1.0.1", Steps = answer, StepsSha256 = sha })).Data);
        Task RunAsync() => StartAsync(world, key, c => (c.ProjectId, c.Version, c.Steps, c.StepsSha256) = (projectId, "1.0.2", answer, sha));

        foreach (var act in new Func<Task>[] { PublishAsync, RunAsync })
        {
            if (isAllowed) await act();
            else (await Should.ThrowAsync<StepsChangedByHandException>(act)).Steps.Question.ShouldBe(StepsQuestion.NeedsAPerson);
        }

        (await CountAsync<AppSetupRun>() - before).ShouldBe(isAllowed ? 1 : 0);
        (await IsMineThereAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task APersonPublishingDirectly_MayReplaceThem()
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await ReaderOfStepsAsync(world);
        var sha = (await StepsAsync(world, projectId, person)).Sha256;

        await AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, PackageId = PackageId, Version = "1.0.1", Steps = PublishStepsAnswers.Replace, StepsSha256 = sha })).Data);

        (await IsMineThereAsync()).ShouldBeFalse();
    }

    // The answer is for the steps of that moment: what somebody does to them before the run comes to publishing is not lost.
    [Fact]
    public async Task StepsThatChangeAfterTheStart_AreNotReplaced()
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await ReaderOfStepsAsync(world);
        var sha = (await StepsAsync(world, projectId, person)).Sha256;

        await StartAsync(world, person, c => (c.ProjectId, c.Version, c.Steps, c.StepsSha256) = (projectId, "1.0.1", PublishStepsAnswers.Replace, sha));
        await ChangeTheScriptAsync("\necho more");
        await RunQueuedAsync();

        var run = await LastRunAsync();
        (run.Status, run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.StepsChangedByHand));
        (await IsMineThereAsync()).ShouldBeTrue();

        (await Should.ThrowAsync<StepsChangedByHandException>(() => StartAsync(world, person, c => (c.ProjectId, c.Version, c.Steps, c.StepsSha256) = (projectId, "1.0.1", PublishStepsAnswers.Replace, sha)))).Steps.Question.ShouldBe(StepsQuestion.ChangedSince);
    }

    // The run would act on it as on a person's word, and nobody checked that a person said it.
    [Fact]
    public async Task ReplacingTheStepsOfAnAppThatIsNotThereYet_IsNotRemembered()
    {
        var world = await SetUpAsync();

        await StartAsync(world, await WithKeyAsync(world.Owner), c => (c.Steps, c.StepsSha256) = (PublishStepsAnswers.Replace, new string('a', 64)));

        (await LastRunAsync()).Steps.ShouldBeNull();
    }

    [Fact]
    public async Task AnAgentsPlanThatReplacesThem_WaitsForThePerson()
    {
        var (world, _) = await SetUpWithChangedStepsAsync();
        var agent = await WithKeyAsync(world.Owner);
        var publish = new PublishPackageCommand { SpaceId = world.SpaceId, PackageId = PackageId, Version = "1.0.1", EnvironmentId = world.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" } };

        var asked = (await PreviewPlanAsync(world, agent, CallerOrigin.Mcp, publish)).Operations.Single();
        asked.Blockers.Select(b => (b.Code, b.Field)).ShouldBe([(PlanIssueCodes.StepsChangedByHand, "steps")]);

        (publish.Steps, publish.StepsSha256) = (PublishStepsAnswers.Replace, System.Text.RegularExpressions.Regex.Match(asked.Blockers.Single().Message, "stepsSha256: ([0-9a-f]{64})").Groups[1].Value);

        var plan = await PreviewPlanAsync(world, agent, CallerOrigin.Mcp, publish);
        plan.Token.ShouldNotBeNull(JsonSerializer.Serialize(plan.Operations.SelectMany(o => o.Blockers)));
        plan.Operations.Single().Details.ShouldContain(d => d.Contains("what was changed is lost"));

        var refused = await Should.ThrowAsync<PlanConfirmationRequiredException>(() => ApplyPlanAsync(world, agent, CallerOrigin.Mcp, plan, publish));
        refused.Confirmation.OnlyInSquid.ShouldBeTrue();
        await Should.ThrowAsync<PlanConfirmationRequiredException>(() => ApplyPlanAsync(world, agent, CallerOrigin.Mcp, plan, publish, refused.Confirmation.PlanId));
        (await IsMineThereAsync()).ShouldBeTrue();

        await AsAsync(world.Owner, mediator => mediator.SendAsync<ApprovePlanCommand, ApprovePlanResponse>(new ApprovePlanCommand { PlanId = refused.Confirmation.PlanId }));

        (await ApplyPlanAsync(world, agent, CallerOrigin.Mcp, plan, publish)).Status.ShouldBe(PlanApplyStatus.Applied);
        (await IsMineThereAsync()).ShouldBeFalse();
    }

    // Steps of a person need not use the port Squid would set.
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task AKeptApp_IsNotRepaired(bool isKept, int publishes)
    {
        var world = await SetUpWithAppAsync();
        var app = await PublishAppVersionAsync(world, world.Owner, "1.0.0", null);
        await ChangeTheScriptAsync(Mine);
        if (isKept) await SqlAsync($"UPDATE project SET json = replace(json, '\"planHash\"', '\"steps\":\"person\",\"planHash\"') WHERE id = {app.ProjectId}");
        var (_, state) = await PublishedAppRunAsync(c => (c.ProjectId, c.Version) = (app.ProjectId, "1.0.1"), world);

        await FailAsync(state, ListensOn("3000"));
        await GoOnAsync();

        var after = await StateAsync(state.Run.Id);
        after.Attempt.Number.ShouldBe(publishes, $"{after.Run.ResultCode} {after.Run.ResultDetail}");
    }

    // What the steps are is what Deploy shows to whoever may see the process.
    [Theory]
    [InlineData(Permission.ProjectView)]
    [InlineData(Permission.ProcessView)]
    public async Task ReadingThem_NeedsBothRights(Permission missing)
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await AddPersonAsync(world.SpaceId, new[] { Permission.ProjectView, Permission.ProcessView }.Where(p => p != missing));

        var refusal = await Record.ExceptionAsync(() => StepsAsync(world, projectId, person));

        refusal.ShouldNotBeNull();
        (await StepsAsync(world, projectId, await AddPersonAsync(world.SpaceId, [Permission.ProjectView, Permission.ProcessView]))).Changed.ShouldBeTrue();
    }

    // An older server beside this one writes its rows without the columns.
    [Fact]
    public async Task ARunOfAnOlderServer_SaysNothingOfTheSteps()
    {
        var columns = await Run<SquidDbContext, List<string>>(db => db.Database.SqlQuery<string>($"SELECT column_name || ' ' || is_nullable || ' ' || data_type AS \"Value\" FROM information_schema.columns WHERE table_name = 'app_setup_run' AND column_name IN ('steps', 'steps_sha256') ORDER BY 1").ToListAsync());

        columns.ShouldBe(["steps YES text", "steps_sha256 YES text"]);
    }

    private Task<AppSetupRun> LastRunAsync() => ReadAsync(r => r.QueryNoTracking<AppSetupRun>(_ => true).OrderByDescending(run => run.Id).FirstAsync());
}
