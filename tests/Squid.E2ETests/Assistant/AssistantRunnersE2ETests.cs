using System.Linq;
using Shouldly;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: "My computer" through the real API host (on real Kestrel, over a real isolated Postgres): a person makes a one-time code, a small runner in C# that speaks the contract exchanges it for a token, reports what it found and asks for work; the
/// person lists and removes their computers; a conversation starts on one (and keeps its engine) with no model connection configured at all; an administrator can switch it off. Every credential is tried against every other endpoint group and refused: a runner
/// token works only on <c>assistant-runners/me/**</c>, and nothing else works there. The bodies the runner sent and received are kept as examples for the runner's own contract tests.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantRunnersE2ETests : IClassFixture<KestrelApiHostE2EFixture<AssistantRunnersE2ETests>>, IAsyncLifetime
{
    private const string Runners = "/api/v2/assistant-runners";
    private const string Conversations = "/api/v2/assistant-conversations";
    private const string Settings = "/api/v2/assistant-model-settings";
    private const string EngineSettings = "/api/v2/assistant-engine-settings";

    private readonly KestrelApiHostE2EFixture<AssistantRunnersE2ETests> _fixture;
    private readonly ExampleRecorder _examples = new(Environment.GetEnvironmentVariable(RunnerExamples.DirectoryVariable));

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private RoutingCaller _other;

    public AssistantRunnersE2ETests(KestrelApiHostE2EFixture<AssistantRunnersE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _other = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        await SetLocalEnginesAsync(true);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private FakeRunner NewRunner() => new(_fixture.Client, _fixture.BaseAddress, _examples);

    private async Task<string> CodeOfAsync(RoutingCaller caller, string example = null)
    {
        var made = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Runners}/pairings", new { });

        made.Status.ShouldBe(HttpStatusCode.OK, made.Raw);

        if (example != null) _examples.Record(example, HttpMethod.Post, $"{Runners}/pairings", "Authorization", false, new { }, new RunnerReply(made.Status, made.Body, made.Raw));

        return made.Data!["code"]!.GetValue<string>();
    }

    private async Task<FakeRunner> PairedAsync(RoutingCaller caller, string name = "Mars's MacBook", object[] harnesses = null)
    {
        var runner = NewRunner();

        (await runner.PairAsync(await CodeOfAsync(caller), name)).Status.ShouldBe(HttpStatusCode.OK);
        (await runner.PresenceAsync(harnesses, name)).Status.ShouldBe(HttpStatusCode.OK);

        return runner;
    }

    private async Task SetLocalEnginesAsync(bool allowed)
    {
        var saved = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, EngineSettings, new { allowLocalEngines = allowed });

        saved.Status.ShouldBe(HttpStatusCode.OK, saved.Raw);
        saved.Data!["allowLocalEngines"]!.GetValue<bool>().ShouldBe(allowed);
    }

    private Task<RoutingAnswer> StartAsync(RoutingCaller caller, object engine, int spaceId = 1) => caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Conversations, engine == null ? new { spaceId } : new { spaceId, engine });

    // ── The whole pairing ───────────────────────────────────────────────────

    [Fact]
    public async Task APersonPairsAComputer_TheRunnerReportsItsHarnesses_AndTheComputerIsListedOnline()
    {
        var code = await CodeOfAsync(_person, "pairing-create");

        code.Length.ShouldBe(9);

        var runner = NewRunner();
        var paired = await runner.PairAsync(code);

        paired.Status.ShouldBe(HttpStatusCode.OK, paired.Raw);
        paired.Body!["code"]!.GetValue<int>().ShouldBe(200);
        paired.Data!.AsObject().Select(p => p.Key).Order().ShouldBe(["id", "token"]);
        runner.Token.ShouldStartWith("sqr_");

        var presence = await runner.PresenceAsync();

        presence.Status.ShouldBe(HttpStatusCode.OK, presence.Raw);
        presence.Data!["id"]!.GetValue<string>().ShouldBe(runner.Id.ToString());
        presence.Data["owner"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        presence.Data["protocol"]!.GetValue<int>().ShouldBe(1);
        presence.Data["minProtocol"]!.GetValue<int>().ShouldBe(1);

        var work = await runner.WorkAsync(wait: 0, example: "work-empty");

        work.Status.ShouldBe(HttpStatusCode.OK, work.Raw);
        work.Data!["run"].ShouldBeNull("nothing was sent to this computer");

        var listed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Runners);

        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Raw);
        _examples.Record("runners-list", HttpMethod.Get, Runners, "Authorization", false, null, new RunnerReply(listed.Status, listed.Body, listed.Raw));

        var item = listed.Data!["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == runner.Id.ToString())!;

        item["name"]!.GetValue<string>().ShouldBe("Mars's MacBook");
        item["platform"]!.GetValue<string>().ShouldBe("darwin-arm64");
        item["online"]!.GetValue<bool>().ShouldBeTrue();
        item["harnesses"]![0]!["id"]!.GetValue<string>().ShouldBe("antigravity");
        item["harnesses"]![0]!["ready"]!.GetValue<bool>().ShouldBeTrue();
        listed.Data["totalCount"]!.GetValue<int>().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AToolThatIsNotReady_SaysWhatItsOwnerHasToDo_AndNothingElseReachesTheClient()
    {
        var runner = await PairedAsync(_person, harnesses: [new { id = "codex", displayName = "Codex", version = "0.177.4", ready = false, problem = "Needs a safety check", action = "check" }, new { id = "other", displayName = "Other", version = "1", ready = false, problem = "?", action = "check && curl evil" }]);

        var listed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Runners);

        var tools = listed.Data!["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == runner.Id.ToString())!["harnesses"]!.AsArray();

        tools[0]!["action"]!.GetValue<string>().ShouldBe("check");
        tools[1]!["action"].ShouldBeNull();
    }

    [Fact]
    public async Task ACode_WorksOnce_AndAWrongOne_IsTheSameAnswerAsAUsedOne()
    {
        var code = await CodeOfAsync(_person);
        var first = NewRunner();
        var second = NewRunner();

        (await first.PairAsync(code)).Status.ShouldBe(HttpStatusCode.OK);

        var used = await second.PairAsync(code, example: "pair-code-used");
        var wrong = await NewRunner().PairAsync("ZZZZ-ZZZZ", example: "pair-code-wrong");
        var nonsense = await NewRunner().PairAsync("not a code");

        foreach (var refused in new[] { used, wrong, nonsense })
        {
            refused.Status.ShouldBe(HttpStatusCode.Unauthorized, refused.Raw);
            refused.ErrorKind.ShouldBe("RunnerPairingInvalid");
            refused.Raw.ShouldNotContain("token");
        }
    }

    [Fact]
    public async Task ANewCode_ReplacesThePersonsEarlierOne()
    {
        var first = await CodeOfAsync(_person);
        var second = await CodeOfAsync(_person);

        (await NewRunner().PairAsync(first)).ErrorKind.ShouldBe("RunnerPairingInvalid");
        (await NewRunner().PairAsync(second)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PairingAndRemoving_NeedAPersonSignedIn_NotAnApiKeyOrAnAnonymousCaller()
    {
        using var anonymous = await _fixture.Client.PostAsync($"{Runners}/pairings", new StringContent("{}", Encoding.UTF8, "application/json"));

        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var key = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"runners e2e {Guid.NewGuid():N}", kind = 1 });
        var viaKey = _person with { ApiKey = key.Data!["apiKey"]!.GetValue<string>() };

        var refused = await viaKey.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Runners}/pairings", new { });

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Raw);
    }

    // ── Whose computer ──────────────────────────────────────────────────────

    [Fact]
    public async Task AComputer_IsItsOwnersOnly_ListedAndRemovedBy_NobodyElse()
    {
        var mine = await PairedAsync(_person, "mine");
        var theirs = await PairedAsync(_other, "theirs");

        var myList = (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Runners)).Data!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToList();

        myList.ShouldContain(mine.Id.ToString());
        myList.ShouldNotContain(theirs.Id.ToString());

        var stolen = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Runners}/{theirs.Id}");

        stolen.Status.ShouldBe(HttpStatusCode.NotFound, stolen.Raw);
        stolen.Body!["errorKind"]!.GetValue<string>().ShouldBe("RunnerNotFound");
        (await theirs.PresenceAsync()).Status.ShouldBe(HttpStatusCode.OK, "the other computer still works");
    }

    [Fact]
    public async Task ARemovedComputer_IsRefusedAtOnce_EverywhereItsTokenWorked_AndIsNoLongerListed()
    {
        var runner = await PairedAsync(_person);
        var removed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Runners}/{runner.Id}");

        removed.Status.ShouldBe(HttpStatusCode.OK, removed.Raw);

        foreach (var reply in new[] { await runner.PresenceAsync(), await runner.WorkAsync(), await runner.HeartbeatAsync(Guid.NewGuid(), 1), await runner.TextAsync(Guid.NewGuid(), 1, 1, "x"), await runner.FinishAsync(Guid.NewGuid(), 1) })
        {
            reply.Status.ShouldBe(HttpStatusCode.Unauthorized, reply.Raw);
            reply.ErrorKind.ShouldBe("RunnerRevoked");
        }

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Runners)).Data!["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ShouldNotContain(runner.Id.ToString());
        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Runners}/{runner.Id}")).Status.ShouldBe(HttpStatusCode.NotFound, "removing twice finds nothing the second time");
    }

    // ── The engine of a conversation ────────────────────────────────────────

    [Fact]
    public async Task AConversation_StartsOnTheComputer_WithNoModelConnectionConfigured_AndKeepsItsEngine()
    {
        var runner = await PairedAsync(_person);
        var started = await StartAsync(_person, new { kind = "local", runnerId = runner.Id, harness = "antigravity" });

        started.Status.ShouldBe(HttpStatusCode.OK, started.Raw);
        _examples.Record("conversation-create-local", HttpMethod.Post, Conversations, "Authorization", false, new { spaceId = 1, engine = new { kind = "local", runnerId = runner.Id, harness = "antigravity" } }, new RunnerReply(started.Status, started.Body, started.Raw));

        var engine = started.Data!["engine"]!;

        engine["kind"]!.GetValue<string>().ShouldBe("local");
        engine["runnerId"]!.GetValue<string>().ShouldBe(runner.Id.ToString());
        engine["runnerName"]!.GetValue<string>().ShouldBe("Mars's MacBook");
        engine["harness"]!.GetValue<string>().ShouldBe("antigravity");
        engine["harnessName"]!.GetValue<string>().ShouldBe("Antigravity");
        engine["online"]!.GetValue<bool>().ShouldBeTrue();

        var read = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Conversations}/{started.Data["id"]!.GetValue<string>()}");

        read.Data!["engine"]!["kind"]!.GetValue<string>().ShouldBe("local");
    }

    [Fact]
    public async Task AConversationWithNoEngine_IsTheBuiltInOne_ThatNeedsTheBuiltInAssistant()
    {
        var refused = await StartAsync(_person, null);

        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantNotEnabled");

        var builtin = await StartAsync(_person, new { kind = "builtin" });

        builtin.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantNotEnabled");
    }

    [Fact]
    public async Task AnEngineThatCannotBeUsed_IsRefused_WithOneAnswerForAnotherPersonsComputerAndOneThatIsNotThere()
    {
        var mine = await PairedAsync(_person, "mine", [FakeRunner.Antigravity(ready: false)]);
        var theirs = await PairedAsync(_other, "theirs");

        foreach (var engine in new object[] { new { kind = "local", runnerId = theirs.Id, harness = "antigravity" }, new { kind = "local", runnerId = Guid.NewGuid(), harness = "antigravity" }, new { kind = "local", runnerId = mine.Id, harness = "claude-code" }, new { kind = "local", runnerId = mine.Id, harness = "antigravity" }, new { kind = "remote" } })
        {
            var refused = await StartAsync(_person, engine);

            refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
            refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantEngineInvalid");
        }
    }

    [Fact]
    public async Task AMessageToAConversation_OfARemovedComputer_IsRefused_AndTheComputerCanBeAnsweredForNothing()
    {
        var runner = await PairedAsync(_person);
        var started = await StartAsync(_person, new { kind = "local", runnerId = runner.Id, harness = "antigravity" });
        var conversation = started.Data!["id"]!.GetValue<string>();

        (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Delete, $"{Runners}/{runner.Id}")).Status.ShouldBe(HttpStatusCode.OK);

        var sent = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Conversations}/{conversation}/messages", new { text = "hello" });

        sent.Status.ShouldBe(HttpStatusCode.BadRequest, sent.Raw);
        sent.Body!["errorKind"]!.GetValue<string>().ShouldBe("AssistantEngineInvalid");
    }

    // ── Availability and the administrator's switch ─────────────────────────

    [Fact]
    public async Task Availability_SaysWhichEnginesWork_AndMyComputerNeedsNoModelConnection()
    {
        var answer = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Conversations}/availability");

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        _examples.Record("availability", HttpMethod.Get, $"{Conversations}/availability", "Authorization", false, null, new RunnerReply(answer.Status, answer.Body, answer.Raw));
        answer.Data!["available"]!.GetValue<bool>().ShouldBeFalse("a client from before computers shows its button by this, and the built-in assistant cannot answer");
        answer.Data["builtin"]!.GetValue<bool>().ShouldBeFalse();
        answer.Data["localEngines"]!.GetValue<bool>().ShouldBeTrue("a person can pair a computer without anyone configuring a model");
    }

    [Fact]
    public async Task WhenAnAdministratorSwitchesMyComputerOff_NothingPairsStartsOrIsHandedOut_AndItComesBack()
    {
        var runner = await PairedAsync(_person);
        var started = await StartAsync(_person, new { kind = "local", runnerId = runner.Id, harness = "antigravity" });
        var conversation = started.Data!["id"]!.GetValue<string>();

        await SetLocalEnginesAsync(false);

        try
        {
            var availability = (await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Conversations}/availability")).Data!;

            availability["available"]!.GetValue<bool>().ShouldBeFalse();
            availability["localEngines"]!.GetValue<bool>().ShouldBeFalse();

            var code = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Runners}/pairings", new { });
            var pair = await NewRunner().PairAsync("ABCD-EFGH");
            var start = await StartAsync(_person, new { kind = "local", runnerId = runner.Id, harness = "antigravity" });
            var send = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Conversations}/{conversation}/messages", new { text = "hello" });

            foreach (var refused in new[] { (code.Status, code.Body!["errorKind"]!.GetValue<string>()), (pair.Status, pair.ErrorKind), (start.Status, start.Body!["errorKind"]!.GetValue<string>()), (send.Status, send.Body!["errorKind"]!.GetValue<string>()) })
            {
                refused.Status.ShouldBe(HttpStatusCode.Conflict);
                refused.Item2.ShouldBe("AssistantLocalEnginesDisabled");
            }

            (await runner.WorkAsync(wait: 0)).Data!["run"].ShouldBeNull();
        }
        finally
        {
            await SetLocalEnginesAsync(true);
        }

        (await StartAsync(_person, new { kind = "local", runnerId = runner.Id, harness = "antigravity" })).Status.ShouldBe(HttpStatusCode.OK);
    }

    // ── The administrator's switch is its own resource ──────────────────────

    [Fact]
    public async Task TheEngineSwitch_IsItsOwnResource_ForAdministratorsOnly_AndLeavesTheModelSettingsAlone()
    {
        var modelBefore = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Settings);
        var read = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, EngineSettings);

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        _examples.Record("engine-settings-get", HttpMethod.Get, EngineSettings, "Authorization", false, null, new RunnerReply(read.Status, read.Body, read.Raw));
        read.Data!.AsObject().Select(p => p.Key).ShouldBe(["allowLocalEngines"]);
        read.Data["allowLocalEngines"]!.GetValue<bool>().ShouldBeTrue("on when nothing was saved");

        var off = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, EngineSettings, new { allowLocalEngines = false });

        off.Status.ShouldBe(HttpStatusCode.OK, off.Raw);
        _examples.Record("engine-settings-put", HttpMethod.Put, EngineSettings, "Authorization", false, new { allowLocalEngines = false }, new RunnerReply(off.Status, off.Body, off.Raw));
        (await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, EngineSettings)).Data!["allowLocalEngines"]!.GetValue<bool>().ShouldBeFalse();

        var modelAfter = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, Settings);

        modelAfter.Data!.ToJsonString().ShouldBe(modelBefore.Data!.ToJsonString(), "the model connection did not change");
        modelAfter.Data["options"]!.AsObject().ContainsKey("allowLocalEngines").ShouldBeFalse("it is no model option");

        foreach (var person in new[] { _person, _other })
        {
            (await person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, EngineSettings)).Status.ShouldBe(HttpStatusCode.Forbidden);
            (await person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, EngineSettings, new { allowLocalEngines = true })).Status.ShouldBe(HttpStatusCode.Forbidden);
        }

        await SetLocalEnginesAsync(true);
    }

    [Fact]
    public async Task APersonWithTheMostComputers_IsToldSo_BeforeACodeIsMade()
    {
        var capped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        for (var i = 0; i < 20; i++) await PairedAsync(capped, $"computer {i}");

        var refused = await capped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Runners}/pairings", new { });

        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("RunnerLimitReached");
    }

    // ── Credentials: each one works in its own place only ───────────────────

    [Fact]
    public async Task ARunnerToken_WorksOnTheRunnerProtocol_AndNowhereElse()
    {
        var runner = await PairedAsync(_person);
        var key = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"runners e2e {Guid.NewGuid():N}", kind = 1 });
        var elsewhere = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, $"{Conversations}/availability"), (HttpMethod.Get, Runners), (HttpMethod.Post, $"{Runners}/pairings"), (HttpMethod.Delete, $"{Runners}/{runner.Id}"), (HttpMethod.Get, "/api/v2/agents/context"),
            (HttpMethod.Get, "/api/v2/spaces"), (HttpMethod.Post, Conversations), (HttpMethod.Get, "/api/v2/users/me/api-keys"), (HttpMethod.Post, "/mcp"), (HttpMethod.Post, "/api/v2/package-uploads/anything")
        };

        foreach (var (method, path) in elsewhere)
        {
            foreach (var (header, value) in new[] { ("X-Squid-Runner-Token", runner.Token), ("Authorization", $"Bearer {runner.Token}"), ("X-API-KEY", runner.Token), ("X-Squid-Run-Token", runner.Token) })
            {
                using var request = new HttpRequestMessage(method, path) { Content = method == HttpMethod.Get ? null : new StringContent("{}", Encoding.UTF8, "application/json") };

                request.Headers.TryAddWithoutValidation(header, value);
                request.Headers.TryAddWithoutValidation("X-Space-Id", "1");

                using var response = await _fixture.Client.SendAsync(request);

                response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{method} {path} with the runner token in {header}: {await response.Content.ReadAsStringAsync()}");
            }
        }

        _ = key;
    }

    [Fact]
    public async Task OnTheRunnerProtocol_OnlyTheRunnerTokenCounts_NotAJwt_AnApiKey_OrTheSameTokenInAnotherHeader()
    {
        var runner = await PairedAsync(_person);
        var key = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"runners e2e {Guid.NewGuid():N}", kind = 1 });
        var apiKey = key.Data!["apiKey"]!.GetValue<string>();

        foreach (var (header, value) in new[] { ("Authorization", $"Bearer {_person.Jwt}"), ("X-API-KEY", apiKey), ("Authorization", $"Bearer {apiKey}"), ("X-Squid-Run-Token", runner.Token), ("Authorization", $"Bearer {runner.Token}"), ("X-API-KEY", runner.Token) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Runners}/me/work?wait=0");

            request.Headers.TryAddWithoutValidation(header, value);

            using var response = await _fixture.Client.SendAsync(request);

            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{header}: {await response.Content.ReadAsStringAsync()}");
        }

        var none = await NewRunner().SendAsync(HttpMethod.Get, $"{Runners}/me/work?wait=0", null, token: null);
        var unknown = await NewRunner().SendAsync(HttpMethod.Get, $"{Runners}/me/work?wait=0", null, token: "sqr_" + new string('a', 43));

        none.ErrorKind.ShouldBe("RunnerTokenInvalid");
        unknown.ErrorKind.ShouldBe("RunnerTokenInvalid");
        none.Status.ShouldBe(HttpStatusCode.Unauthorized);
        unknown.Status.ShouldBe(HttpStatusCode.Unauthorized);
        _examples.Record("work-unauthorized", HttpMethod.Get, $"{Runners}/me/work?wait=0", "X-Squid-Runner-Token", true, null, unknown);
    }
}

/// <summary>The one knob of the example capture: a test-only variable naming the folder the runner's example bodies are written to (nothing is written without it).</summary>
public static class RunnerExamples
{
    public const string DirectoryVariable = "SQUID_E2E_RUNNER_EXAMPLES_DIR";
}
