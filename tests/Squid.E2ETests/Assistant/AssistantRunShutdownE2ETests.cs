using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: a rolling deploy on real Kestrel. A browser keeps the event stream of a working run open and the model is mid-answer; the host is stopped. The stream must end at once (the client reconnects to another replica) instead of holding the
/// host's 30 second wait for open responses, and the worker must hand the run back: Queued again, attempt unchanged, no takeover counted, so the next replica continues it as a plain claim.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantRunShutdownE2ETests : IClassFixture<AssistantRunShutdownE2ETests.HostFixture>, IAsyncLifetime
{
    private const string Base = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";

    public sealed class HostFixture : KestrelApiHostE2EFixture<AssistantRunShutdownE2ETests>;

    private readonly HostFixture _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private DeliveryWorld _world;
    private StubModelServer _stub;

    public AssistantRunShutdownE2ETests(HostFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _world = await DeliverySeed.CreateAsync(_fixture, $"asst-stop-{Guid.NewGuid():N}");
        _stub = await StubModelServer.StartAsync();
    }

    public async Task DisposeAsync() => await _stub.DisposeAsync();

    [Fact]
    public async Task StoppingTheHost_WithAnOpenEventStream_EndsTheStreamAtOnce_AndGivesTheRunBackQueued_WithNoTakeover()
    {
        var endpoint = $"{_stub.Root}/v1";
        var tested = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Settings}/connection-tests", new { format = "openai-chat", endpoint, apiKey = StubModelServer.Key, model = "stub-model" });

        tested.Data!["passed"]!.GetValue<bool>().ShouldBeTrue(tested.Raw);

        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, Settings, new { enabled = true, format = "openai-chat", endpoint, apiKey = StubModelServer.Key, model = "stub-model", options = new { maxConcurrentRuns = 3 } });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);

        _stub.Script = (_, _) => new StubTurn(["partial answer"], Hold: ct => Task.Delay(Timeout.Infinite, ct));

        var created = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = _world.SpaceId });
        var conversation = created.Data!["id"]!.GetValue<string>();
        var sent = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/{conversation}/messages", new { text = "hi" });
        var run = sent.Data!["run"]!["id"]!.GetValue<string>();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/{conversation}/runs/{run}/events");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _person.Jwt);

        using var response = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var kinds = new List<string>();

        while (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
        {
            if (line.StartsWith("event: ")) kinds.Add(line[7..]);

            if (kinds.Contains("text.delta")) break;
        }

        kinds.ShouldContain("text.delta", "the run is mid-answer and a browser is watching");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var stopping = _fixture.StopHostAsync();
        var ended = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync() != null)
            {
            }
        });

        await ended.WaitAsync(TimeSpan.FromSeconds(10));
        await stopping.WaitAsync(TimeSpan.FromSeconds(20));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15), "the host did not wait its 30 seconds for an open stream");
        (await ScalarAsync(_fixture, $"SELECT status || '/' || attempt || '/' || takeovers || '/' || coalesce(lease_owner, 'none') FROM assistant_run WHERE id = '{run}'")).ShouldBe("Queued/1/0/none", "handed back for a plain claim: no owner, no takeover counted");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM assistant_event WHERE run_id = '{run}' AND kind = 'run.finished'")).ShouldBe("0");
    }
}
