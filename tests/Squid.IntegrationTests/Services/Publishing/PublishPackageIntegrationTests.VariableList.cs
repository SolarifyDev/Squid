using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The list of an app's variables: what is stored, whether the online version has it, and who may read it.</summary>
public partial class PublishPackageIntegrationTests
{
    private async Task<AppVariablesDto> VariablesOfAsync(Space space, int projectId, int? userId = null)
    {
        AppVariablesDto list = null;

        await Run<IMediator>(async mediator => list = (await mediator.RequestAsync<GetAppVariablesRequest, GetAppVariablesResponse>(new GetAppVariablesRequest { SpaceId = space.SpaceId, ProjectId = projectId })).Data, b =>
        {
            if (userId is { } id) b.RegisterInstance<ICurrentUser>(new Publisher(id)).SingleInstance();
        });

        return list;
    }

    private static List<string> Lines(AppVariablesDto list) => list.Items.Select(v => $"{v.Name}={v.Value ?? "(secret)"} {(v.InUse == null ? "unknown" : v.InUse == true ? "online" : "not online")}").ToList();

    private Task EndAsync(int taskId, string state) => Run<IRepository>(repository => repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, state), CancellationToken.None));

    [Fact]
    public async Task TheList_SaysWhatTheOnlineVersionHas_AndNeverShowsASecret()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");

        var first = await PublishWithAsync(space, "1.0.0", Give("DATABASE_URL", Secret), Give("LEVEL", "info", secret: false), Give("REGION", "eu", secret: false));

        Lines(await VariablesOfAsync(space, first.ProjectId)).ShouldBe(["DATABASE_URL=(secret) not online", "LEVEL=info not online", "REGION=eu not online"], "nothing is online yet");

        await EndAsync(first.TaskId, TaskState.Success);

        Lines(await VariablesOfAsync(space, first.ProjectId)).ShouldBe(["DATABASE_URL=(secret) online", "LEVEL=info online", "REGION=eu online"]);

        var second = await PublishWithAsync(space, "1.0.1", Give("DATABASE_URL", Secret), Give("LEVEL", "debug", secret: false), Give("NEW", "1"));
        await EndAsync(second.TaskId, TaskState.Failed);

        Lines(await VariablesOfAsync(space, first.ProjectId)).ShouldBe(["DATABASE_URL=(secret) unknown", "LEVEL=debug not online", "NEW=(secret) not online", "REGION=eu online"], "version 1.0.0 still runs");

        await EndAsync(second.TaskId, TaskState.Success);

        Lines(await VariablesOfAsync(space, first.ProjectId)).ShouldBe(["DATABASE_URL=(secret) online", "LEVEL=debug online", "NEW=(secret) online", "REGION=eu online"], "the newest that worked is the one online");
        (await VariablesOfAsync(space, first.ProjectId)).CanEdit.ShouldBeTrue();
    }

    [Fact]
    public async Task ASaveOfTheVariablesPage_WritesAllOfThemAnew_AndOnlyTheChangedOneIsNotOnline()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        var app = await PublishWithAsync(space, "1.0.0", Give("A", "same", secret: false));
        await EndAsync(app.TaskId, TaskState.Success);
        var before = (await StoredVariablesAsync()).Single().Id;

        await CorrectOnTheVariablesPageAsync(app.ProjectId, "same");

        (await StoredVariablesAsync()).Single().Id.ShouldNotBe(before);
        Lines(await VariablesOfAsync(space, app.ProjectId)).ShouldBe(["A=same online"]);

        await CorrectOnTheVariablesPageAsync(app.ProjectId, "other");

        Lines(await VariablesOfAsync(space, app.ProjectId)).ShouldBe(["A=other not online"]);
    }

    [Fact]
    public async Task OneFromTheVariablesPage_IsListedAsSuch_BesideTheAppsOwn()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        var app = await PublishWithAsync(space, "1.0.0", Give("A", "own", secret: false));
        var variableSetId = (await ProjectAsync(app.ProjectId)).VariableSetId;

        await Run<IVariableDataProvider>(variables => variables.AddVariablesAsync(variableSetId, [new Variable { Name = AppVariableNames.Name("A"), Value = "everywhere", Type = VariableType.String }, new Variable { Name = "Ordinary", Value = "1", Type = VariableType.String }], CancellationToken.None));

        (await VariablesOfAsync(space, app.ProjectId)).Items.Select(v => (v.Name, v.Value, v.IsFromVariablesPage)).ShouldBe([("A", "own", false), ("A", "everywhere", true)]);
    }

    [Theory]
    [InlineData("unrestricted", true)]
    [InlineData("project:in", true)]
    [InlineData("env:prod", true)]
    [InlineData("env:other", false)]
    [InlineData("project:other", false)]
    [InlineData("group:other", false)]
    public async Task OnlyWhoMaySeeVariablesWhereTheAppRuns_ReadsThem(string scope, bool allowed)
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp(), "1.0.0");
        var app = await PublishWithAsync(world.Space, "1.0.0", Give("A", "1", secret: false));
        var userId = await GrantPublisherAsync(world, scope);

        var refused = await Record.ExceptionAsync(async () => Lines(await VariablesOfAsync(world.Space, app.ProjectId, userId)).ShouldBe(["A=1 not online"]));

        if (allowed) refused.ShouldBeNull();
        else refused.ShouldBeOfType<PermissionDeniedException>();
    }

    [Theory]
    [InlineData(Permission.VariableView)]
    [InlineData(Permission.ProjectView)]
    [InlineData(Permission.VariableEdit)]
    public async Task EachRight_IsAskedForByItself(Permission missing)
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp(), "1.0.0");
        var app = await PublishWithAsync(world.Space, "1.0.0", Give("A", "1"));
        var userId = await GrantPublisherAsync(world, "unrestricted");
        await TakePermissionAwayAsync("publisher-unrestricted", missing);

        if (missing == Permission.VariableEdit) (await VariablesOfAsync(world.Space, app.ProjectId, userId)).CanEdit.ShouldBeFalse();
        else (await Should.ThrowAsync<PermissionDeniedException>(() => VariablesOfAsync(world.Space, app.ProjectId, userId))).Permission.ShouldBe(missing);
    }

    [Fact]
    public async Task AProjectThatIsNoApp_IsNotFound()
    {
        var space = await SetUpAsync();
        await InsertOtherProjectAsync(space);
        var projectId = await QueryAsync(r => r.QueryNoTracking<Project>(p => p.Name == "Ordinary").Select(p => p.Id).SingleAsync());

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => VariablesOfAsync(space, projectId));
    }
}
