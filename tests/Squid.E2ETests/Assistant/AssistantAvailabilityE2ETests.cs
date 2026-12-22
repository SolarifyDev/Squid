using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Account;
using Xunit;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: <c>GET api/v2/assistant-conversations/availability</c> over HTTP through the real API host (JWT and API-key authentication, the Mediator pipeline) on a real isolated Postgres. Any signed-in caller, a
/// person without AdministerSystem and an API key included, learns whether the assistant is on and tested; an anonymous caller is refused. The administrator switches the assistant on through the real test-then-save flow
/// against a real Kestrel stub. The literal route must win over <c>{conversationId}</c>.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantAvailabilityE2ETests : IClassFixture<ApiHostE2EFixture<AssistantAvailabilityE2ETests>>, IAsyncLifetime
{
    private const string Path = "/api/v2/assistant-conversations/availability";
    private const string Settings = "/api/v2/assistant-model-settings";

    private readonly ApiHostE2EFixture<AssistantAvailabilityE2ETests> _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private StubModelServer _stub;

    public AssistantAvailabilityE2ETests(ApiHostE2EFixture<AssistantAvailabilityE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _stub = await StubModelServer.StartAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    // The built-in assistant follows the administrator's switch; "available" is also true while people may use their own computer (see AssistantRunnersE2ETests).
    private async Task<bool?> AvailableAsync(RoutingCaller caller, Credential credential)
    {
        var answer = await caller.SendAsync(_fixture.Client, credential, HttpMethod.Get, Path);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);

        return answer.Data!["builtin"]!.GetValue<bool>();
    }

    private async Task SaveAsync(bool enabled)
    {
        var form = new { format = "openai-chat", endpoint = $"{_stub.Root}/v1", apiKey = StubModelServer.Key, model = "stub-model" };

        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", form);

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled, form.format, form.endpoint, form.apiKey, form.model, options = new { maxConcurrentRuns = 3, maxSteps = 10, maxOutputTokens = 1024 } });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);
    }

    [Fact]
    public async Task APersonWithoutAdministerSystem_LearnsWhetherTheAssistantIsAvailable_AsItIsSwitchedOnAndOff()
    {
        await SaveAsync(enabled: false);

        (await AvailableAsync(_person, Credential.Jwt)).ShouldBe(false, "tested but switched off");

        await SaveAsync(enabled: true);

        (await AvailableAsync(_person, Credential.Jwt)).ShouldBe(true);

        await SaveAsync(enabled: false);

        (await AvailableAsync(_person, Credential.Jwt)).ShouldBe(false);
    }

    [Fact]
    public async Task TheAnswer_IsTheSquidEnvelope_WithTheAvailableFlag_AndWhichEnginesWork()
    {
        await SaveAsync(enabled: true);

        var answer = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Path);

        answer.Body!["code"]!.GetValue<int>().ShouldBe(200);
        answer.Data!.AsObject().Select(p => p.Key).ShouldBe(["available", "builtin", "localEngines"]);
        answer.Data["available"]!.GetValue<bool>().ShouldBeTrue();
        answer.Data["builtin"]!.GetValue<bool>().ShouldBeTrue();
        answer.Data["localEngines"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task AnApiKey_IsAnsweredToo_AndAnAnonymousCallerIsRefused()
    {
        var key = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"availability e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent });
        var viaKey = _person with { ApiKey = key.Data!["apiKey"]!.GetValue<string>() };

        (await AvailableAsync(viaKey, Credential.ApiKey)).ShouldNotBeNull();

        using var anonymous = await _fixture.Client.GetAsync(Path);

        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
