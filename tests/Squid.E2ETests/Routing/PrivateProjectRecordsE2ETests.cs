using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database (see <see cref="DeletedProjectRecordsE2ETests"/>). A private and an open project of space 1 are
/// each deployed once through the API, read by everybody, deleted through the API, and read again: each person gets the same status and the same body as before. The setting itself is put into its
/// table, because no request sets it yet.
/// </summary>
[Trait("Category", "E2E")]
public class PrivateProjectRecordsE2ETests(ApiHostE2EFixture<PrivateProjectRecordsE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<PrivateProjectRecordsE2ETests>>
{
    private const string TaskEvents = "/api/v2/tasks/{task}/events";

    private static readonly string[] Reads =
    [
        "/api/v2/releases/{release}",
        "/api/v2/releases?projectId={project}",
        "/api/v2/deployments/{deployment}",
        "/api/v2/tasks/{task}",
        "/api/v2/tasks/{task}/logs",
        "/api/v2/tasks?projectId={project}",
        "/api/v2/events?projectId={project}",
        TaskEvents
    ];

    // What seeing an open project comes with: its releases, not what a deployment and its task logged, nor the history.
    private static readonly string[] SeenByMembers = ["/api/v2/releases/{release}", "/api/v2/releases?projectId={project}"];

    private static readonly Dictionary<string, int> Nothing = new() { ["project"] = 987654, ["release"] = 987654, ["deployment"] = 987654, ["task"] = 987654 };

    private readonly DeliveryApi _api = new(fixture.Client);

    [Fact]
    public async Task PrivateProject_IsMissingForTheSpace_AndStaysSoOnceDeleted()
    {
        var project = await DeployAsync("private");
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var named = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1, project["project"]);
        var viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);
        await SetAccessAsync(project["project"], ProjectAccess.Private);

        var before = await ReadAllAsync(project, owner, named, viewer);
        await DeleteAsync(owner, project["project"]);
        var after = await ReadAllAsync(project, owner, named, viewer);

        before[owner].ShouldAllBe(answer => answer.Status == HttpStatusCode.OK);
        before[named].ShouldAllBe(answer => answer.Status == HttpStatusCode.OK);
        before[viewer].ShouldAllBe(answer => answer.Status != HttpStatusCode.OK);
        before[viewer].Select(answer => (answer.Path, answer.Status)).ShouldBe((await ReadAllAsync(Nothing, viewer))[viewer].Select(answer => (answer.Path, answer.Status)), "it is answered like a project that does not exist");
        ShouldBeTheSame(before, after);
    }

    [Fact]
    public async Task OpenProject_IsReadByEveryMemberOfTheSpace_AndStaysSoOnceDeleted()
    {
        var project = await DeployAsync("open");
        var elsewhere = await DeliverySeed.CreateAsync(fixture, $"elsewhere-{Guid.NewGuid():N}"[..20]);
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var member = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1, elsewhere.ProjectId);
        var stranger = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, await SpaceIsolation.CreateSpaceAsync(fixture));

        (await ReadAllAsync(project, member))[member].ShouldAllBe(answer => answer.Status == HttpStatusCode.Forbidden, "the project is not open yet");
        await SetAccessAsync(project["project"], ProjectAccess.Open);

        var before = await ReadAllAsync(project, owner, member, stranger);
        await DeleteAsync(owner, project["project"]);
        var after = await ReadAllAsync(project, owner, member, stranger);

        before[owner].ShouldAllBe(answer => answer.Status == HttpStatusCode.OK);
        before[member].Where(answer => answer.Status == HttpStatusCode.OK).Select(answer => answer.Path).ShouldBe(SeenByMembers, ignoreOrder: true);
        before[stranger].ShouldAllBe(answer => answer.Status != HttpStatusCode.OK);
        ShouldBeTheSame(before, after);
    }

    private static void ShouldBeTheSame(Dictionary<DeliveryCaller, List<Answer>> before, Dictionary<DeliveryCaller, List<Answer>> after)
    {
        foreach (var (caller, answers) in before) after[caller].ShouldBe(answers);
    }

    private sealed record Answer(string Path, HttpStatusCode Status, string Raw);

    private async Task<Dictionary<DeliveryCaller, List<Answer>>> ReadAllAsync(Dictionary<string, int> project, params DeliveryCaller[] callers)
    {
        var read = new Dictionary<DeliveryCaller, List<Answer>>();

        foreach (var caller in callers)
        {
            read[caller] = [];

            foreach (var path in Reads) read[caller].Add(path == TaskEvents ? await FollowAsync(caller, project) : await ReadAsync(caller, path, project));
        }

        return read;
    }

    private async Task<Answer> ReadAsync(DeliveryCaller caller, string path, Dictionary<string, int> project)
    {
        var answer = await _api.GetAsync(caller, Fill(path, project));

        return new Answer(path, answer.Status, answer.Raw);
    }

    // The task never runs here, so its stream stays open: whether it was opened is all that is read of it.
    private async Task<Answer> FollowAsync(DeliveryCaller caller, Dictionary<string, int> project)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Fill(TaskEvents, project));
        request.Headers.Authorization = new("Bearer", caller.Jwt);
        request.Headers.Add("X-Space-Id", "1");

        using var response = await fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        return new Answer(TaskEvents, response.StatusCode, string.Empty);
    }

    private static string Fill(string path, Dictionary<string, int> ids) => ids.Aggregate(path, (filled, id) => filled.Replace($"{{{id.Key}}}", id.Value.ToString(), StringComparison.Ordinal));

    private async Task<Dictionary<string, int>> DeployAsync(string name)
    {
        var world = await DeliverySeed.CreateAsync(fixture, $"{name}-{Guid.NewGuid():N}"[..20]);
        var owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var release = await _api.PostAsync(owner, "/api/v2/releases", new { version = "1.0.0", projectId = world.ProjectId, channelId = world.ChannelId });
        var releaseId = release.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"Creating a release failed: {release.Raw}");
        var (deploymentId, taskId) = await InsertDeploymentAsync(world, releaseId);

        return new Dictionary<string, int> { ["project"] = world.ProjectId, ["release"] = releaseId, ["deployment"] = deploymentId, ["task"] = taskId };
    }

    private async Task<(int DeploymentId, int TaskId)> InsertDeploymentAsync(DeliveryWorld world, int releaseId)
    {
        var task = new ServerTask { Name = "Deploy", Description = "Deploy", QueueTime = DateTimeOffset.UtcNow, State = "Pending", ServerTaskType = "Deploy", ProjectId = world.ProjectId, EnvironmentId = world.EnvironmentId, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow, BusinessProcessState = "Queued", StateOrder = 1, Weight = 1, BatchId = 0, JSON = string.Empty, HasWarningsOrErrors = false, ServerNodeId = Guid.NewGuid(), DurationSeconds = 0, DataVersion = [] };
        var deployment = new Deployment { Name = "Deploy", SpaceId = 1, ChannelId = world.ChannelId, ProjectId = world.ProjectId, ReleaseId = releaseId, EnvironmentId = world.EnvironmentId, DeployedBy = 1, CreatedDate = DateTimeOffset.UtcNow, Json = string.Empty };

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();

            deployment.TaskId = task.Id;
            await repository.InsertAsync(deployment);
            await unitOfWork.SaveChangesAsync();
        });

        return (deployment.Id, task.Id);
    }

    private Task SetAccessAsync(int projectId, ProjectAccess access) => fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(new ProjectAccessSetting { ProjectId = projectId, SpaceId = 1, Access = access });
        await unitOfWork.SaveChangesAsync();
    });

    // What the host remembered about the project's space is dropped, as a restart does.
    private async Task DeleteAsync(DeliveryCaller owner, int projectId)
    {
        var deleted = await _api.SendAsync(owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/projects/{projectId}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        fixture.Services.GetRequiredService<IResourceSpaceCache>().Clear();
    }
}
