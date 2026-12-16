using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Xunit;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: the assistant's model connection over HTTP through the real API host (JWT and API-key authentication, MVC conventions, the Mediator
/// pipeline with authorization and the human-only gate) on a TestServer over a real isolated Postgres, calling a real Kestrel stub on a loopback port
/// that speaks OpenAI Chat Completions and Anthropic Messages as server-sent events. Nothing reaches a real provider.
/// </summary>
[Trait("Category", "E2E")]
public class AssistantModelConnectionE2ETests : IClassFixture<ApiHostE2EFixture<AssistantModelConnectionE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-model-settings";

    private readonly ApiHostE2EFixture<AssistantModelConnectionE2ETests> _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _spaceOwner;
    private StubModelServer _stub;

    public AssistantModelConnectionE2ETests(ApiHostE2EFixture<AssistantModelConnectionE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _spaceOwner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _stub = await StubModelServer.StartAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    private string Endpoint(string format) => format == "anthropic" ? _stub.Root : $"{_stub.Root}/v1";

    private object Form(string format, string key = StubModelServer.Key, string model = "stub-model") => new { format, endpoint = Endpoint(format), apiKey = key, model };

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task SaveThenTest_Passes_ThenEnableIsAllowed_AndTheKeyIsNeverReturned(string format)
    {
        _stub.Answer = StubAnswer.CallsTool;

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", Form(format));

        tested.Status.ShouldBe(HttpStatusCode.OK, tested.Raw);
        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);
        tested.Data["checks"]!.AsArray().Count.ShouldBe(3);
        tested.Data["checks"]![2]!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);
        tested.Raw.ShouldNotContain(StubModelServer.Key);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Put, Base, new { enabled = true, format, endpoint = Endpoint(format), apiKey = StubModelServer.Key, model = "stub-model" });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);
        saved.Data!["enabled"]!.GetValue<bool>().ShouldBeTrue();
        saved.Data["apiKeyConfigured"]!.GetValue<bool>().ShouldBeTrue();
        saved.Data["testedSuccessfully"]!.GetValue<bool>().ShouldBeTrue();
        saved.Raw.ShouldNotContain(StubModelServer.Key);

        var read = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base);

        read.Raw.ShouldNotContain(StubModelServer.Key);
        read.Data!["model"]!.GetValue<string>().ShouldBe("stub-model");
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task TheStub_ReceivedTheRealToolDefinition(string format)
    {
        _stub.Bodies.Clear();

        await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", Form(format));

        var body = _stub.Bodies.First()!;

        body["stream"]!.GetValue<bool>().ShouldBeTrue();
        body["model"]!.GetValue<string>().ShouldBe("stub-model");
        (body["tools"]![0]!["name"] ?? body["tools"]![0]!["function"]!["name"])!.GetValue<string>().ShouldBe("echo");
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AWrongKey_FailsTheConnectionCheck_WithTheReason_AndLeaksNeitherTheKeyNorTheProviderBody(string format)
    {
        const string wrong = "wrong-key-not-real";

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", Form(format, key: wrong));

        tested.Status.ShouldBe(HttpStatusCode.OK, tested.Raw);
        tested.Data!["passed"]!.GetValue<bool>().ShouldBeFalse();
        tested.Data["checks"]![0]!["passed"]!.GetValue<bool>().ShouldBeFalse();
        tested.Data["checks"]![0]!["reason"]!.GetValue<string>().ShouldContain("401");
        tested.Data["checks"]![0]!["suggestion"]!.GetValue<string>().ShouldContain("API key");
        tested.Raw.ShouldNotContain(wrong);
        tested.Raw.ShouldNotContain(StubModelServer.BodyCanary);
        tested.Raw.ShouldNotContain(StubModelServer.Key);
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task AModelThatNeverCallsTheTool_PassesTheConnection_ButFailsTheToolCheck(string format)
    {
        _stub.Answer = StubAnswer.TextOnly;

        try
        {
            var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", Form(format));

            tested.Data!["passed"]!.GetValue<bool>().ShouldBeFalse();
            tested.Data["checks"]![0]!["passed"]!.GetValue<bool>().ShouldBeTrue();
            tested.Data["checks"]![1]!["passed"]!.GetValue<bool>().ShouldBeFalse();
            tested.Data["checks"]![1]!["suggestion"]!.GetValue<string>().ShouldContain("pick a model that supports tool calling");
            tested.Data["checks"]![2]!["passed"]!.GetValue<bool>().ShouldBeFalse();
        }
        finally
        {
            _stub.Answer = StubAnswer.CallsTool;
        }
    }

    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task TheContextCheck_RunsTheRealContextToolAsThePersonTesting_AndSendsItsResultToTheModel(string format)
    {
        _stub.Bodies.Clear();

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", Form(format));

        tested.Data!["checks"]![2]!["name"]!.GetValue<string>().ShouldBe("Reading Squid");
        tested.Data["checks"]![2]!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var turn = _stub.Bodies.Last()!.ToJsonString();

        turn.ShouldContain("echo", Case.Sensitive, "the model's real first answer (its call of the test tool) is replayed, not an invented call");
        turn.ShouldContain("agentContractVersion", Case.Insensitive);
    }

    [Fact]
    public async Task Enabling_WithoutATestOfTheseSettings_IsRefused409()
    {
        var answer = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Base, new { enabled = true, format = "openai-chat", endpoint = Endpoint("openai-chat"), apiKey = StubModelServer.Key, model = "never-tested-model" });

        answer.Status.ShouldBe(HttpStatusCode.Conflict, answer.Raw);
        answer.Raw.ShouldNotContain(StubModelServer.Key);
    }

    [Fact]
    public async Task Formats_AreListedWithTheirFields_ForTheForm()
    {
        var answer = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/formats");

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Data!["items"]!.AsArray().Select(f => f!["kind"]!.GetValue<string>()).ShouldBe(["anthropic", "openai-chat"]);
        answer.Data["items"]![0]!["fields"]!.AsArray().Select(f => f!["key"]!.GetValue<string>()).ShouldBe(["endpoint", "apiKey", "model"]);
    }

    [Fact]
    public async Task Formats_CarryTheDescribedOptions_TheFormRendersWithoutHardCodingThem()
    {
        var answer = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/formats");

        foreach (var format in answer.Data!["items"]!.AsArray())
        {
            var options = format!["options"]!.AsArray();

            options.Select(o => o!["key"]!.GetValue<string>()).ShouldBe(["maxRunMinutes", "maxSteps", "maxOutputTokens", "contextWindowTokens", "maxConcurrentRuns", "extraRequestFields"]);
            options[0]!["min"]!.GetValue<int>().ShouldBe(1);
            options[0]!["max"]!.GetValue<int>().ShouldBe(1440);
            options[0]!["defaultText"]!.GetValue<string>().ShouldBe("No limit");
            options[0]!["defaultValue"].ShouldBeNull();
            options[1]!["defaultValue"]!.GetValue<int>().ShouldBe(200);
            options[5]!["kind"]!.GetValue<string>().ShouldBe("JsonObject");
            options[5]!["maxLength"]!.GetValue<int>().ShouldBe(8192);
        }
    }

    [Fact]
    public async Task TheOptions_AreSavedAndReadBackAsOneObject_UnsetOnesNull()
    {
        var options = new { maxRunMinutes = 45, maxSteps = (int?)null, maxOutputTokens = 2000, contextWindowTokens = (int?)null, maxConcurrentRuns = 4, extraRequestFields = new { reasoning_effort = "low", top_p = (string)null } };

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", new { format = "openai-chat", endpoint = Endpoint("openai-chat"), apiKey = StubModelServer.Key, model = "stub-model", options });

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Base, new { enabled = true, format = "openai-chat", endpoint = Endpoint("openai-chat"), apiKey = StubModelServer.Key, model = "stub-model", options });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        var read = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base);
        var back = read.Data!["options"]!;

        back["maxRunMinutes"]!.GetValue<int>().ShouldBe(45);
        back["maxSteps"].ShouldBeNull();
        back["maxOutputTokens"]!.GetValue<int>().ShouldBe(2000);
        back["contextWindowTokens"].ShouldBeNull();
        back["maxConcurrentRuns"]!.GetValue<int>().ShouldBe(4);
        back["extraRequestFields"]!["reasoning_effort"]!.GetValue<string>().ShouldBe("low");
        back["extraRequestFields"]!.AsObject().ContainsKey("top_p").ShouldBeTrue("a null that removes a field is kept");
        read.Data["testedSuccessfully"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task TheConnectionTest_SendsTheExtraFieldsAndTheOutputLimit_ToTheModel()
    {
        lock (_stub.Bodies) _stub.Bodies.Clear();

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/connection-tests", new { format = "openai-chat", endpoint = Endpoint("openai-chat"), apiKey = StubModelServer.Key, model = "stub-model", options = new { maxOutputTokens = 1500, extraRequestFields = new { reasoning_effort = "high" } } });

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        lock (_stub.Bodies)
        {
            _stub.Bodies.Count.ShouldBe(2);
            _stub.Bodies.ShouldAllBe(b => b!["reasoning_effort"]!.GetValue<string>() == "high" && b["max_tokens"]!.GetValue<int>() == 1500 && b["model"]!.GetValue<string>() == "stub-model");
        }
    }

    [Theory]
    [InlineData("{\"maxSteps\":5000}", "Max model calls per run")]
    [InlineData("{\"maxRunMinutes\":0}", "Max run time (minutes)")]
    [InlineData("{\"extraRequestFields\":{\"model\":\"other\"}}", "\\\"model\\\"")]
    [InlineData("{\"extraRequestFields\":[1]}", "JSON object")]
    public async Task InvalidOptions_Answer400_NamingTheSetting_AndNothingIsSaved(string options, string expected)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse($"{{\"enabled\":false,\"format\":\"openai-chat\",\"endpoint\":\"{Endpoint("openai-chat")}\",\"apiKey\":\"{StubModelServer.Key}\",\"model\":\"invalid-options-model\",\"options\":{options}}}");
        var answer = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Base, body);

        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Raw);
        answer.Raw.ShouldContain(expected);
        answer.Raw.ShouldNotContain(StubModelServer.Key);
        (await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Base)).Data!["model"]!.GetValue<string>().ShouldNotBe("invalid-options-model");
    }

    [Fact]
    public async Task WithoutAdministerSystem_EveryRouteAnswers403()
    {
        foreach (var (method, path, body) in new (HttpMethod, string, object)[] { (HttpMethod.Get, Base, null), (HttpMethod.Get, $"{Base}/formats", null), (HttpMethod.Put, Base, Form("openai-chat")), (HttpMethod.Post, $"{Base}/connection-tests", Form("openai-chat")) })
        {
            var answer = await _spaceOwner.SendAsync(_fixture.Client, Credential.Jwt, method, path, body);

            answer.Status.ShouldBe(HttpStatusCode.Forbidden, $"{method} {path}: {answer.Raw}");
        }
    }
}
