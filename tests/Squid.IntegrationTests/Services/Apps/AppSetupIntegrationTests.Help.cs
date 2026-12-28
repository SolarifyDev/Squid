using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>What a run and an app say can be done about a failure.</summary>
public partial class AppSetupIntegrationTests
{
    private async Task<AppSetupDto> ShownAsync(int runId) => AppSetupProjection.Describe(await StateAsync(runId));

    [Theory]
    [InlineData("name", "name_taken", "name", "change_field")]
    [InlineData("port", "ValidationFailed", "containerPort", "change_field")]
    [InlineData("server", "server_not_usable", "machineId", "change_field")]
    [InlineData("server of the app", "server_not_usable", null, "retry")]
    public async Task ARefusedRun_KeepsWhy_AndSaysWhatHelps(string what, string reason, string helpField, string action)
    {
        var world = await SetUpWithAppAsync();
        var app = what == "server of the app" ? await PublishAppVersionAsync(world, world.Owner, "1.0.0", null) : null;
        var run = await StartAsync(world, change: c =>
        {
            c.PackageId = AppPackage;
            if (app != null) (c.ProjectId, c.Version) = (app.ProjectId, "1.0.1");
            if (what == "port") c.ContainerPort = 8080;
        });

        if (what == "name") await PublishDirectlyAsync(world, world.Owner, "1.0.0");
        if (what == "port") await SqlAsync($"UPDATE app_setup_run SET container_port = 99999 WHERE id = {run.Id}");
        if (what.StartsWith("server")) await SqlAsync($"UPDATE machine SET is_disabled = true WHERE id = {world.MachineId}");
        await RunQueuedAsync();

        var shown = await ShownAsync(run.Id);
        var stored = (await StateAsync(run.Id)).Run;

        (shown.ResultCode, stored.ResultReason).ShouldBe((AppSetupResultCodes.Refused, reason), shown.ResultDetail);
        stored.ResultField.ShouldBe(what is "name" or "port" ? helpField : null, "the field that was refused");
        shown.Help.Actions[0].ShouldBe(action);
        shown.Help.Fields.ShouldBe(helpField == null ? null : [helpField]);
    }

    // What helps with an older try would put an old version over the one that is there.
    [Theory]
    [InlineData("run")]
    [InlineData("deployment")]
    public async Task OnlyTheNewestTry_HasHelp(string later)
    {
        var (world, state) = await PublishedAppRunAsync();
        await FailAsync(state, ListensOn("3000", code: PublishFailureCodes.BuildFailed));
        await GoOnAsync();

        (await ShownAsync(state.Run.Id)).Help.Actions[0].ShouldBe(PublishHelpActions.NewVersion);
        (await AppOfAsync(world, state.Run.ProjectId.Value)).Problem.Help.Actions[0].ShouldBe(PublishHelpActions.NewVersion);

        if (later == "run") await StartAsync(world, change: c => (c.PackageId, c.ProjectId, c.Version) = (AppPackage, state.Run.ProjectId, "1.0.1"));
        else await PublishAppVersionAsync(world, world.Owner, "1.0.1", state.Run.ProjectId);

        (await ShownAsync(state.Run.Id)).ShouldSatisfyAllConditions(s => s.Help.ShouldBeNull(), s => s.ResultCode.ShouldBe(PublishFailureCodes.BuildFailed));

        var app = await AppOfAsync(world, state.Run.ProjectId.Value);
        app.Versions.Select(v => v.Problem).ShouldAllBe(p => p == null || p.Help == null, "an older publish in the list is history");
    }

    private Task<AppDetailDto> AppOfAsync(World world, int projectId) => AsAsync(world.Owner, async mediator => (await mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { SpaceId = world.SpaceId, ProjectId = projectId })).Data);

    [Fact]
    public async Task ARunThatGoesOn_OrWorked_HasNoHelp()
    {
        var (_, state) = await PublishedAppRunAsync();
        (await ShownAsync(state.Run.Id)).Help.ShouldBeNull();

        await FinishAsync(state);
        await GoOnAsync();
        (await ShownAsync(state.Run.Id)).ShouldSatisfyAllConditions(s => s.Status.ShouldBe(AppSetupStatus.Succeeded), s => s.Help.ShouldBeNull());
    }

    [Fact]
    public async Task ARunOfAnOlderServer_SaysNoReason()
    {
        (await Run<SquidDbContext, List<string>>(db => db.Database.SqlQuery<string>($"SELECT column_name || ' ' || is_nullable || ' ' || data_type || COALESCE(column_default, '') AS \"Value\" FROM information_schema.columns WHERE table_name = 'app_setup_run' AND column_name IN ('result_reason', 'result_field') ORDER BY 1").ToListAsync())).ShouldBe(["result_field YES text", "result_reason YES text"]);
    }
}
