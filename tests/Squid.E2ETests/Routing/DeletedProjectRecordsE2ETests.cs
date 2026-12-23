using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
/// High fidelity: the production API host (JWT authentication, MVC conventions and filters, the Mediator pipeline with space membership,
/// authorization, role scopes and validation, the global exception filter) on a TestServer over a real, isolated Postgres database. A project
/// of space 1 with a release, a step and its variables is deleted through the API, which leaves them stored, and what the host remembered
/// about their space is dropped, as a restart does. The owner of another space is then answered 404 for each, by its own id and by the
/// project's, and changes nothing; in space 1 its owner and a role limited to the project read them as before the delete, and a role limited
/// to another project is answered 403.
/// </summary>
[Trait("Category", "E2E")]
public class DeletedProjectRecordsE2ETests : IClassFixture<ApiHostE2EFixture<DeletedProjectRecordsE2ETests>>, IAsyncLifetime
{
    private const string Version = "4.2.0-left-behind";

    private static readonly string[] ReadsOfWhatIsLeft =
    [
        "/api/v2/releases/{release}",
        "/api/v2/releases/{release}/variable-snapshot",
        "/api/v2/releases?projectId={project}",
        "/api/v2/channels/{channel}",
        "/api/v2/channels?projectId={project}",
        "/api/v2/deployment-processes/{process}",
        "/api/v2/deployment-processes/{process}/steps",
        "/api/v2/deployment-processes/{process}/steps/{step}",
        "/api/v2/variable-sets/{variables}",
        "/api/v2/projects/{project}/package-references"
    ];

    // These also need the project itself, so nobody is answered them any more.
    private static readonly string[] ReadsOfTheProject = ["/api/v2/projects/{project}/progression", "/api/v2/releases/{release}/progression"];

    private sealed record World(int OtherSpace, DeliveryCaller Owner, DeliveryCaller OtherOwner, DeliveryCaller LimitedToIt, DeliveryCaller LimitedElsewhere, Dictionary<string, int> Ids, Dictionary<string, string> ReadBefore);

    private static World _world;

    private readonly ApiHostE2EFixture<DeletedProjectRecordsE2ETests> _fixture;
    private readonly DeliveryApi _api;

    public DeletedProjectRecordsE2ETests(ApiHostE2EFixture<DeletedProjectRecordsE2ETests> fixture)
    {
        _fixture = fixture;
        _api = new DeliveryApi(fixture.Client);
    }

    public static TheoryData<string> Reads => new([.. ReadsOfWhatIsLeft, .. ReadsOfTheProject]);

    public static TheoryData<string> LeftReads => new(ReadsOfWhatIsLeft);

    public async Task InitializeAsync() => _world ??= await SeedWorldAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_ByTheOwnerOfAnotherSpace_IsAnsweredAsMissing(string path)
    {
        var answer = await ReadAsync(_world.OtherOwner, path, _world.OtherSpace);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Raw.ShouldNotContain(Version);
    }

    [Theory]
    [InlineData("PUT", "/api/v2/releases/{release}", """{"release":{"version":"taken","releaseNote":"taken"}}""")]
    [InlineData("PUT", "/api/v2/releases/{release}/variable-snapshot", null)]
    [InlineData("DELETE", "/api/v2/releases/{release}", null)]
    [InlineData("DELETE", "/api/v2/channels/{channel}", null)]
    [InlineData("POST", "/api/v2/deployment-processes/{process}/steps", """{"step":{"name":"taken","stepType":"Action"}}""")]
    [InlineData("DELETE", "/api/v2/deployment-processes/{process}/steps/{step}", null)]
    [InlineData("DELETE", "/api/v2/variable-sets/{variables}", null)]
    public async Task Change_ByTheOwnerOfAnotherSpace_IsAnsweredAsMissing_AndChangesNothing(string method, string path, string body)
    {
        var before = await StoredAsync();

        var answer = await _api.SendAsync(_world.OtherOwner, Credential.Jwt, _world.OtherSpace, new HttpMethod(method), Fill(path), body);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        (await StoredAsync()).ShouldBe(before);
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_ByARoleLimitedToAnotherProject_IsRefused(string path)
    {
        var answer = await ReadAsync(_world.LimitedElsewhere, path);

        answer.Status.ShouldBe(HttpStatusCode.Forbidden, answer.Raw);
    }

    [Theory]
    [MemberData(nameof(LeftReads))]
    public async Task Read_ByWhoCouldReadItBeforeTheDelete_StillAnswersIt(string path)
    {
        var owner = await ReadAsync(_world.Owner, path);
        var limitedToIt = await ReadAsync(_world.LimitedToIt, path);

        owner.Status.ShouldBe(HttpStatusCode.OK, owner.Raw);
        owner.Raw.ShouldBe(_world.ReadBefore[path]);
        limitedToIt.Status.ShouldBe(HttpStatusCode.OK, limitedToIt.Raw);
    }

    private Task<DeliveryResponse> ReadAsync(DeliveryCaller caller, string path, int spaceId = 1) => _api.GetAsync(caller, Fill(path), spaceId);

    private static string Fill(string path, Dictionary<string, int> ids = null) => (ids ?? _world.Ids).Aggregate(path, (filled, id) => filled.Replace($"{{{id.Key}}}", id.Value.ToString(), StringComparison.Ordinal));

    private async Task<World> SeedWorldAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var otherSpace = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var project = await DeliverySeed.CreateAsync(_fixture, $"deleted-{suffix}");
        var elsewhere = await DeliverySeed.CreateAsync(_fixture, $"elsewhere-{suffix}");
        var owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var otherOwner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, otherSpace);
        var limitedToIt = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1, project.ProjectId);
        var limitedElsewhere = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, 1, elsewhere.ProjectId);
        var ids = await CreateRecordsAsync(owner, project);
        var readBefore = new Dictionary<string, string>();

        foreach (var path in ReadsOfWhatIsLeft) readBefore[path] = (await _api.GetAsync(owner, Fill(path, ids))).Raw;

        await DeleteAsync(owner, project.ProjectId);

        return new World(otherSpace, owner, otherOwner, limitedToIt, limitedElsewhere, ids, readBefore);
    }

    private async Task<Dictionary<string, int>> CreateRecordsAsync(DeliveryCaller owner, DeliveryWorld project)
    {
        var process = await _fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<DeploymentProcess>(p => p.ProjectId == project.ProjectId).Select(p => p.Id).SingleAsync());
        var variables = await _fixture.Run<IRepository, int>(repository => repository.QueryNoTracking<VariableSet>(v => v.OwnerType == VariableSetOwnerType.Project && v.OwnerId == project.ProjectId).Select(v => v.Id).SingleAsync());
        var step = await _api.PostAsync(owner, $"/api/v2/deployment-processes/{process}/steps", new { step = new { name = "left-behind", stepType = "Action", condition = "Success", startTrigger = "StartAfterPrevious" } });
        var release = await _api.PostAsync(owner, "/api/v2/releases", new { version = Version, projectId = project.ProjectId, channelId = project.ChannelId });

        return new Dictionary<string, int> { ["project"] = project.ProjectId, ["channel"] = project.ChannelId, ["process"] = process, ["variables"] = variables, ["step"] = IdOf(step), ["release"] = IdOf(release) };
    }

    private static int IdOf(DeliveryResponse created) => created.Data?["id"]?.GetValue<int>() ?? throw new InvalidOperationException($"Creating a record of the project failed: {created.Raw}");

    private async Task DeleteAsync(DeliveryCaller owner, int projectId)
    {
        var deleted = await _api.SendAsync(owner, Credential.Jwt, 1, HttpMethod.Delete, $"/api/v2/projects/{projectId}");

        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        _fixture.Services.GetRequiredService<IResourceSpaceCache>().Clear();
    }

    // Everything the refused changes would have touched, as Postgres holds it.
    private Task<string> StoredAsync() => _fixture.Run<IRepository, string>(async repository =>
    {
        var (project, process) = (_world.Ids["project"], _world.Ids["process"]);
        var releases = await repository.QueryNoTracking<Release>(r => r.ProjectId == project).OrderBy(r => r.Id).ToListAsync();
        var channels = await repository.QueryNoTracking<Channel>(c => c.ProjectId == project).OrderBy(c => c.Id).ToListAsync();
        var steps = await repository.QueryNoTracking<DeploymentStep>(s => s.ProcessId == process).OrderBy(s => s.Id).ToListAsync();
        var variableSets = await repository.QueryNoTracking<VariableSet>(v => v.OwnerType == VariableSetOwnerType.Project && v.OwnerId == project).OrderBy(v => v.Id).ToListAsync();

        return JsonSerializer.Serialize(new { releases, channels, steps, variableSets });
    });
}
