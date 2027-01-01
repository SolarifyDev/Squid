using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Models.Deployments.Project;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>What publishing notes on a project is publishing's: creating or editing a project neither adds, changes nor removes it.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string OtherMarker = "\"squidPublish\":{\"packageId\":\"Somebody.Elses\",\"recipe\":\"static-site\",\"planHash\":\"x\"}";

    [Theory]
    [InlineData("{\"description\":\"Our shop\"}", "{\"description\":\"Our shop\",{0}}")]              // removes it
    [InlineData("{\"description\":\"Our shop\"," + OtherMarker + "}", "{\"description\":\"Our shop\",{0}}")] // changes it
    [InlineData("{}", "{{0}}")]
    [InlineData("", "{{0}}")]
    public async Task EditingAnApp_LeavesItTheAppItIs_AndPublishingGoesOn(string sent, string kept)
    {
        var (space, projectId) = await PublishedAppAsync();
        var before = await ProjectAsync(projectId);

        await EditAsync(before, sent);

        (await ProjectAsync(projectId)).Json.ShouldBe(kept.Replace("{0}", before.Json[1..^1]));
        (await GetAppsAsync(space)).Single().ProjectId.ShouldBe(projectId);

        await AssertPublishesNextVersionAsync(space, projectId);
    }

    // As before: a request without any Json is refused by the database, for an app as for every other project, and changes nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEditWithoutAnyJson_IsStillRefused(bool isApp)
    {
        var (_, projectId) = await PublishedAppAsync();
        var app = await ProjectAsync(projectId);
        var edited = isApp ? app : await ProjectAsync(await CreateAsync(app, "Plain", "{\"description\":\"Plain\"}"));

        await Should.ThrowAsync<DbUpdateException>(() => EditAsync(edited, null));

        (await ProjectAsync(edited.Id)).Json.ShouldBe(edited.Json);
    }

    // A page opened before the last publish sends the plan of then back; taking it would make the next publish rebuild the process for nothing.
    [Fact]
    public async Task AnEditFromAPageOpenedBeforeTheLastPublish_DoesNotBringTheOldPlanBack()
    {
        var (space, projectId) = await PublishedAppAsync();
        var current = await ProjectAsync(projectId);
        var opened = new PublishedProjectMarker(PackageId, "static-site", "an older plan").ToJson("{\"description\":\"Our shop\"}");
        var steps = (await StepsAsync(current.DeploymentProcessId)).Select(s => s.Id).ToList();

        await EditAsync(current, opened);

        PublishedProjectMarker.TryParse((await ProjectAsync(projectId)).Json).ShouldBe(PublishedProjectMarker.TryParse(current.Json));

        await AssertPublishesNextVersionAsync(space, projectId);
        (await StepsAsync(current.DeploymentProcessId)).Select(s => s.Id).ShouldBe(steps, "the plan is the same, so the process was left alone");
    }

    [Fact]
    public async Task EditingAnotherProject_DoesNotMakeItAnApp_AndKeepsTheRestAsSent()
    {
        var (space, projectId) = await PublishedAppAsync();
        var other = await ProjectAsync(await CreateAsync(await ProjectAsync(projectId), "Plain", "{\"SourceId\":\"Projects-1\"}"));

        await EditAsync(other, "{ \"SourceId\": \"Projects-1\", " + OtherMarker + ",\"description\":\"商店 <b>\"}");

        (await ProjectAsync(other.Id)).Json.ShouldBe("{\"SourceId\":\"Projects-1\",\"description\":\"商店 <b>\"}");

        await EditAsync(other, "{ \"SourceId\": \"Projects-1\" }");

        (await ProjectAsync(other.Id)).Json.ShouldBe("{ \"SourceId\": \"Projects-1\" }");
        (await GetAppsAsync(space)).Single().ProjectId.ShouldBe(projectId);
    }

    [Fact]
    public async Task AProjectSomebodyCreates_IsNoApp_WhateverItsJsonSays_AndPublishingItsPackageMakesOne()
    {
        var (space, projectId) = await PublishedAppAsync();
        var copied = await ProjectAsync(projectId);

        var created = await CreateAsync(copied, "Copy", "{\"description\":\"A copy\"," + OtherMarker + "}");

        (await ProjectAsync(created)).Json.ShouldBe("{\"description\":\"A copy\"}");
        (await GetAppsAsync(space)).Single().ProjectId.ShouldBe(projectId);

        await AssertPublishesNextVersionAsync(space, projectId);
    }

    private async Task<(Space Space, int ProjectId)> PublishedAppAsync()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");

        var app = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0" });

        return (space, app.ProjectId);
    }

    private async Task AssertPublishesNextVersionAsync(Space space, int projectId)
    {
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var next = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = projectId, PackageId = PackageId, Version = "1.0.1" });

        next.ProjectId.ShouldBe(projectId);
        (await StepNamesAsync(projectId)).ShouldBe(["Deploy package", "Serve site"], "nothing was added a second time");
    }

    private Task EditAsync(Project project, string json) => Run<IMediator>(mediator => mediator.SendAsync<UpdateProjectCommand, UpdateProjectResponse>(new UpdateProjectCommand { Id = project.Id, Project = ModelOf(project, project.Name, json) }));

    private Task<int> CreateAsync(Project like, string name, string json) => Run<IMediator, int>(async mediator => (await mediator.SendAsync<CreateProjectCommand, CreateProjectResponse>(new CreateProjectCommand { Project = ModelOf(like, name, json) })).Data.Id);

    private static CreateOrUpdateProjectModel ModelOf(Project project, string name, string json) => new() { Name = name, Slug = name.ToLowerInvariant(), SpaceId = project.SpaceId, ProjectGroupId = project.ProjectGroupId, LifecycleId = project.LifecycleId, Json = json };

    private static byte[] NodeApp(string content) => Zip(("package.json", """{"scripts":{"start":"node server.js"}}"""), ("server.js", content));

    // An app from before this was kept, on an upgraded server: its next version writes it down and leaves its steps alone. From then on the app keeps it, whatever a new app would get.
    [Fact]
    public async Task TheNodeVersionOfAnApp_IsWrittenDownWithItsNextVersion_AndKept()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, NodeApp("0"), NodeApp("1"), NodeApp("2"));

        var first = await PublishTextAsync(space, "1.0.0", null);
        await SetRuntimeAsync(first.ProjectId, null);

        var second = await PublishTextAsync(space, "1.0.1", null);

        second.ProcessUpdated.ShouldBeFalse();
        (await MarkerAsync(first.ProjectId)).Runtime.ShouldBe("node 24");

        await SetRuntimeAsync(first.ProjectId, "node 22");
        await PublishTextAsync(space, "1.0.0", null);
        await PublishTextAsync(space, "1.0.2", null);

        (await MarkerAsync(first.ProjectId)).Runtime.ShouldBe("node 22");
        (await ScriptOfAsync(first.ProjectId)).ShouldContain(Convert.ToBase64String("FROM node:22"u8)[..16]);
    }

    private Task SetRuntimeAsync(int projectId, string runtime) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var project = await repository.Query<Project>(p => p.Id == projectId).SingleAsync();
        var json = System.Text.Json.Nodes.JsonNode.Parse(project.Json).AsObject();

        json.Remove(PublishedProjectMarker.RuntimeKey);
        if (runtime != null) json[PublishedProjectMarker.RuntimeKey] = runtime;
        project.Json = json.ToJsonString();

        await unitOfWork.SaveChangesAsync();
    });
}
