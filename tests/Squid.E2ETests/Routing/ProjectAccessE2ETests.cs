using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: <c>GET</c> and <c>PUT api/v2/projects/{id}/access</c> over HTTP through the production API host on a TestServer over a real, isolated Postgres database, with callers holding
/// real built-in roles through teams.
/// </summary>
[Trait("Category", "E2E")]
public class ProjectAccessE2ETests(ApiHostE2EFixture<ProjectAccessE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<ProjectAccessE2ETests>>, IAsyncLifetime
{
    private const int Missing = 987654;

    private readonly DeliveryApi _api = new(fixture.Client);

    private int _project;
    private DeliveryCaller _owner;
    private DeliveryCaller _projectOwner;
    private DeliveryCaller _viewer;

    public async Task InitializeAsync()
    {
        _project = (await DeliverySeed.CreateAsync(fixture, $"access-{Guid.NewGuid():N}"[..20])).ProjectId;
        _owner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        _projectOwner = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectOwner, 1, _project);
        _viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task AProjectOwner_ClosesTheProjectToTheSpace_AndOpensItAgain(Credential credential)
    {
        (await AccessAsync(_viewer)).ShouldBe("FollowsSpace");

        await SetAsync(_projectOwner, credential, "Private");

        (await AccessAsync(_projectOwner)).ShouldBe("Private");
        (await AccessAsync(_owner)).ShouldBe("Private");
        (await _api.GetAsync(_viewer, $"/api/v2/projects/{_project}")).Status.ShouldBe(HttpStatusCode.NotFound);
        (await _api.GetAsync(_viewer, Path(_project))).Status.ShouldBe(HttpStatusCode.NotFound);

        await SetAsync(_projectOwner, credential, "FollowsSpace");

        (await _api.GetAsync(_viewer, $"/api/v2/projects/{_project}")).Status.ShouldBe(HttpStatusCode.OK);
        (await HistoryAsync()).ShouldBe([("FollowsSpace", "Private"), ("Private", "FollowsSpace")]);
    }

    [Fact]
    public async Task SomebodyWhoMayOnlySeeTheProject_IsRefused_AndToldWhichRolesMay()
    {
        var refused = await PutAsync(_viewer, Credential.Jwt, _project, new { access = "Open" });

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Raw);
        refused.Body!["missingPermission"]!.GetValue<string>().ShouldBe("ProjectAccessEdit");
        refused.Body["suggestedRoles"]!.AsArray().Select(role => role!.GetValue<string>()).ShouldBe(["Space Owner", "Project Owner"]);
        (await AccessAsync(_owner)).ShouldBe("FollowsSpace");
    }

    // An empty body must not open what was closed.
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"access":null}""")]
    [InlineData("""{"access":7}""")]
    [InlineData("""{"access":"Everybody"}""")]
    public async Task WithoutAKnownSetting_NothingChanges(string body)
    {
        await SetAsync(_owner, Credential.Jwt, "Private");

        var answer = await PutAsync(_owner, Credential.Jwt, _project, body);

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
        (await AccessAsync(_owner)).ShouldBe("Private");
    }

    [Fact]
    public async Task TheProjectOfTheAddress_IsTheOneThatIsSet()
    {
        var other = (await DeliverySeed.CreateAsync(fixture, $"access-other-{Guid.NewGuid():N}"[..20])).ProjectId;

        var answer = await PutAsync(_owner, Credential.Jwt, _project, new { projectId = other, access = "Private" });

        answer.Data!["projectId"]!.GetValue<int>().ShouldBe(_project, answer.Raw);
        (await AccessAsync(_owner)).ShouldBe("Private");
        (await AccessAsync(_owner, other)).ShouldBe("FollowsSpace");
    }

    [Fact]
    public async Task AProjectThatDoesNotExist_IsNotFound()
    {
        (await _api.GetAsync(_owner, Path(Missing))).Status.ShouldBe(HttpStatusCode.NotFound);
        (await PutAsync(_owner, Credential.Jwt, Missing, new { access = "Open" })).Status.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AnAiAgent_IsRefused_EvenWithTheKeyOfAnOwner()
    {
        var key = await _api.PostAsync(_owner, "/api/v2/users/me/api-keys", new { purpose = $"access e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });
        var agent = _owner with { ApiKey = key.Data!["apiKey"]!.GetValue<string>() };

        var refused = await PutAsync(agent, Credential.ApiKey, _project, new { access = "Open" });

        (refused.Status, refused.Body!["errorKind"]!.GetValue<string>()).ShouldBe((HttpStatusCode.Forbidden, "HumanOnlyOperation"), refused.Raw);
        (await AccessAsync(_owner)).ShouldBe("FollowsSpace");
    }

    private static string Path(int projectId) => $"/api/v2/projects/{projectId}/access";

    private Task<DeliveryResponse> PutAsync(DeliveryCaller caller, Credential credential, int projectId, object body) => _api.SendAsync(caller, credential, 1, HttpMethod.Put, Path(projectId), body);

    private async Task SetAsync(DeliveryCaller caller, Credential credential, string access)
    {
        var set = await PutAsync(caller, credential, _project, new { access });

        set.Status.ShouldBe(HttpStatusCode.OK, set.Raw);
        set.Data!["access"]!.GetValue<string>().ShouldBe(access);
    }

    private async Task<string> AccessAsync(DeliveryCaller caller, int? projectId = null)
    {
        var read = await _api.GetAsync(caller, Path(projectId ?? _project));

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);

        return read.Data!["access"]!.GetValue<string>();
    }

    private async Task<List<(string Old, string New)>> HistoryAsync()
    {
        var history = await _api.GetAsync(_owner, $"/api/v2/events?projectId={_project}&documentType=Project&take=100");
        var changes = history.Data!["items"]!.AsArray().Select(e => JsonNode.Parse(e!["referencesJson"]!.GetValue<string>())!["Changes"]).Where(c => c != null).Reverse().SelectMany(c => c!.AsArray());

        return changes.Where(c => c!["Field"]!.GetValue<string>() == "Access").Select(c => (c!["OldValue"]!.GetValue<string>(), c["NewValue"]!.GetValue<string>())).ToList();
    }
}
