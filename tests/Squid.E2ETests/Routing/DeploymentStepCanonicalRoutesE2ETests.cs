using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Constants;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: DeploymentStepController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication,
/// MVC conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a
/// real, isolated Postgres database, with callers holding real built-in roles through teams. Steps are sub-resources of their deployment
/// process (<c>api/v2/deployment-processes/{processId}/steps</c>): the route's process is the authority, and a step of another process is not
/// found under it. Steps are placed in a space only through their process, so space isolation is the process list's (covered there); a
/// project-scoped caller is refused another project's steps. No step outcome is a conflict.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentStepCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentStepCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Processes = "/api/v2/deployment-processes";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<DeploymentStepCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;
    private PinnedProject _project;
    private PinnedProject _other;

    public DeploymentStepCanonicalRoutesE2ETests(ApiHostE2EFixture<DeploymentStepCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    private string Steps => $"{Processes}/{_project.ProcessId}/steps";

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"steps-{Guid.NewGuid():N}");
        _other = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"other-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheStep_InTheRoutesProcess(Credential credential)
    {
        var created = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Steps, new { processId = _other.ProcessId, step = Step("created") });
        var id = created.Data!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Data!["processId"]!.GetValue<int>().ShouldBe(_project.ProcessId, "the route's process wins over the body's");
        created.Header("Location").ShouldBe($"{Steps}/{id}");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        ServerTimestamps.AtStoredPrecision(read.Data!).ShouldBe(ServerTimestamps.AtStoredPrecision(created.Data!));
    }

    [Fact]
    public async Task CreateRunScriptFromGit_RoundTripsTheRepositoryConfiguration()
    {
        var source = new Dictionary<string, string>
        {
            [SpecialVariables.Action.ScriptSource] = SpecialVariables.ScriptSources.GitRepository,
            [SpecialVariables.Action.GitRepositoryUrl] = "https://example.com/team/scripts.git",
            [SpecialVariables.Action.GitReference] = "release-scripts",
            [SpecialVariables.Action.ScriptPath] = "scripts/deploy.sh"
        };
        var step = new
        {
            name = "Run the deployment script",
            stepType = SpecialVariables.StepTypes.RunScript,
            condition = "Success",
            startTrigger = SpecialVariables.StartTriggers.StartAfterPrevious,
            packageRequirement = "LetSquidDecide",
            actions = new[]
            {
                new
                {
                    name = "Run the deployment script",
                    actionType = SpecialVariables.ActionTypes.Script,
                    properties = source.Select(property => new { propertyName = property.Key, propertyValue = property.Value }).ToArray()
                }
            }
        };

        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Steps, new { step });
        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);

        var read = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, created.Header("Location"));
        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);

        var properties = read.Data!["actions"]!.AsArray().Single()!["properties"]!.AsArray()
            .ToDictionary(property => property!["propertyName"]!.GetValue<string>(), property => property!["propertyValue"]!.GetValue<string>());

        foreach (var (key, value) in source)
            properties[key].ShouldBe(value);

        properties.ShouldNotContainKey(SpecialVariables.Action.ScriptBody);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Read_AnswersTheLegacyBody(Credential credential)
    {
        var id = await CreateAsync(_project, "read");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-steps/detail/{id}");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Steps}/{id}");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Missing)]
    public async Task OrdinaryStepLists_AbsentProcess_ReturnEmptyPages(int processId)
    {
        var legacy = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/deployment-steps/list?processId={processId}");
        var canonical = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Processes}/{processId}/steps");

        legacy.Status.ShouldBe(HttpStatusCode.OK, legacy.Raw);
        legacy.Data!["count"]!.GetValue<int>().ShouldBe(0);
        legacy.Data["steps"]!.AsArray().ShouldBeEmpty();
        canonical.Status.ShouldBe(HttpStatusCode.OK, canonical.Raw);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(0);
        canonical.Data["items"]!.AsArray().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingStep_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Steps}/{Missing}", method == "PUT" ? new { step = Step("missing") } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task StepOfAnotherProcess_IsNotFoundUnderThisOne_AndLeftAlone(string method)
    {
        var foreign = await CreateAsync(_other, "foreign");

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), $"{Steps}/{foreign}", method == "PUT" ? new { step = Step("hijacked") } : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        (await StepAsync(foreign))!.Name.ShouldStartWith("foreign-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task UpdateAndDelete_TheRouteIdsWin_OverBodyAndQueryIds(Credential credential)
    {
        var target = await CreateAsync(_project, "target");
        var bystander = await CreateAsync(_project, "bystander");

        var updated = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Steps}/{target}", new { id = bystander, processId = _other.ProcessId, step = Step("renamed") });
        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Steps}/{target}?ids={bystander}&processId={_other.ProcessId}");

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Data!["id"]!.GetValue<int>().ShouldBe(target);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await StepAsync(target)).ShouldBeNull();
        (await StepAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameStepsTheLegacyListShows(Credential credential)
    {
        await CreateAsync(_project, "listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/deployment-steps/list?processId={_project.ProcessId}&pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Steps}?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK, canonical.Raw);
        canonical.Data!["items"]!.ToJsonString().ShouldBe(legacy.Data!["steps"]!.ToJsonString());
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task StepOrder_IsReplacedForTheRoutesProcess_AsTheLegacyReorderWould(Credential credential)
    {
        var project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"order-{Guid.NewGuid():N}");
        var first = await CreateAsync(project, "first");
        var second = await CreateAsync(project, "second");
        var reversed = new[] { new { stepId = second, stepOrder = 1 }, new { stepId = first, stepOrder = 2 } };

        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Processes}/{project.ProcessId}/step-order", new { processId = _other.ProcessId, stepOrders = reversed });
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/deployment-steps/reorder", new { processId = project.ProcessId, stepOrders = reversed });

        canonical.Status.ShouldBe(HttpStatusCode.OK, canonical.Raw);
        canonical.Data!["steps"]!.AsArray().Select(s => s!["id"]!.GetValue<int>()).ShouldBe([second, first]);
        canonical.Data!["steps"]!.ToJsonString().ShouldBe(legacy.Data!.ToJsonString());
    }

    [Fact]
    public async Task StepOrder_NormalizesZeroBasedAndTiedPositionsInRequestOrder()
    {
        var first = await CreateAsync(_project, "first");
        var second = await CreateAsync(_project, "second");
        var third = await CreateAsync(_project, "third");
        var stepOrders = new[]
        {
            new { stepId = first, stepOrder = 1 },
            new { stepId = third, stepOrder = 0 },
            new { stepId = second, stepOrder = 0 }
        };

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put,
            $"{Processes}/{_project.ProcessId}/step-order", new { stepOrders });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        var steps = answer.Data!["steps"]!.AsArray();
        steps.Select(s => s!["id"]!.GetValue<int>()).ShouldBe([third, second, first]);
        steps.Select(s => s!["stepOrder"]!.GetValue<int>()).ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task StepOrder_AcceptsEmptyListForEmptyProcess()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put,
            $"{Processes}/{_project.ProcessId}/step-order", new { stepOrders = Array.Empty<object>() });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Data!["steps"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task LegacyBulkDelete_DeletesExistingStepsAndReportsInvalidAndMissingIds()
    {
        var target = await CreateAsync(_project, "target");
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post,
            "/api/deployment-steps/delete", new { ids = new[] { 0, target, -1, Missing } });

        answer.Code.ShouldBe(200, answer.Raw);
        answer.Data!["failIds"]!.AsArray().Select(id => id!.GetValue<int>()).ShouldBe([0, -1, Missing]);
        (await StepAsync(target)).ShouldBeNull();
    }

    [Fact]
    public async Task Delete_UnknownStepZero_IsNotFound()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Steps}/0");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/deployment-steps/create", new { processId = _project.ProcessId, step = Step("denied") });
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Steps, new { step = Step("denied") });

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task List_OfAnOutOfScopeProcess_IsForbiddenToAProjectScopedCaller()
    {
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [_project.ProjectId], 1);

        var own = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Steps);
        var foreign = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Processes}/{_other.ProcessId}/steps");

        own.Status.ShouldBe(HttpStatusCode.OK, own.Raw);
        foreign.Status.ShouldBe(HttpStatusCode.Forbidden, foreign.Raw);
    }

    [Fact]
    public async Task List_WithAnInvalidPage_IsABadRequest()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Steps}?take=0");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/deployment-steps/create")]
    [InlineData("POST", "/api/deployment-steps/update")]
    [InlineData("POST", "/api/deployment-steps/reorder")]
    [InlineData("POST", "/api/deployment-steps/delete")]
    [InlineData("GET", "/api/deployment-steps/list")]
    [InlineData("GET", "/api/deployment-steps/detail/987654")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path)
    {
        var answer = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796083200");
        answer.Header("Link").ShouldBe($"<{Processes}>; rel=\"successor-version\"", "the successor needs the step's process, which a legacy route does not carry in its path");
    }

    private static object Step(string name) => new { name = $"{name}-{Guid.NewGuid():N}", stepType = "Action", condition = "Success", startTrigger = "StartAfterPrevious", packageRequirement = "LetSquidDecide", properties = new[] { new { propertyName = "Squid.Step.Note", propertyValue = name } } };

    private async Task<int> CreateAsync(PinnedProject project, string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Processes}/{project.ProcessId}/steps", new { step = Step(name) })).Data!["id"]!.GetValue<int>();

    private Task<Squid.Core.Persistence.Entities.Deployments.DeploymentStep> StepAsync(int id) => _fixture.Run<IDeploymentStepDataProvider, Squid.Core.Persistence.Entities.Deployments.DeploymentStep>(provider => provider.GetDeploymentStepByIdAsync(id));
}
