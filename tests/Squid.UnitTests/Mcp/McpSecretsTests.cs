using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Mcp;
using Squid.Core.Services.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// Secrets through the invoker's real pipeline: an argument that looks like a credential refuses the call before anything is sent and never
/// echoes the value; a preview that waits for secrets sends the person to Squid's page by URL elicitation when the request allows it (with a
/// request state sealed to this caller and tool call), and otherwise answers the links and the arguments to preview again with; a retry with the
/// state puts the slots in place of the "new" markers; a decline answers the plain result; and a secret is never asked for in a form.
/// </summary>
public class McpSecretsTests
{
    private const string SlotId = "slot-abc";

    private readonly McpTestHost _host = new();

    // ── The guardrail ───────────────────────────────────────────────────────

    public static TheoryData<string> SecretShaped() =>
    [
        "API-" + new string('Q', 30),
        "-----BEGIN OPENSSH " + "PRIVATE KEY-----\nabc",
        "-----BEGIN " + "PRIVATE KEY-----",
        "eyJ" + "hbGciOiJIUzI1NiJ9" + ".eyJ" + "zdWIiOiIxMjM0NTY3ODkwIn0" + ".c2lnbmF0dXJlLXNpZ25hdHVyZQ",
        "AKIA" + "ABCDEFGHIJKLMNOP",
        "ghp_" + new string('a', 36),
        "github_pat_" + new string('b', 30),
        "xoxb-" + "1234567890-abcdef",
        "sk_live_" + new string('c', 24),
        "AIza" + new string('d', 35)
    ];

    [Theory]
    [MemberData(nameof(SecretShaped))]
    public async Task AnArgumentThatLooksLikeASecret_RefusesTheCall_SendsNothing_AndNeverEchoesIt(string secret)
    {
        var result = await _host.CallAsync(McpTools.PreviewPlan, new { operations = new object[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { name = "prod", description = $"key {secret}" } } } });

        result.IsError.ShouldBe(true);
        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("SecretInPlainArgument");
        Structured(result)["nextStep"]!.GetValue<string>().ShouldBe(McpNextSteps.UseASecretSlot);
        Text(result).ShouldContain("/operations/0/body/description");
        Text(result).ShouldNotContain(secret);
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("3f786850e387550fdab836ed7e6dc881de23001b3f786850e387550fdab836ed")] // a sha-256
    [InlineData("0b9e1a8c-5d0e-4c5f-9a3e-2f0d6c4b7a11")]                             // a guid
    [InlineData("sqp1.eyJ2IjoxfQ.c2lnbmF0dXJl")]                                     // a plan token
    [InlineData("API-short")]
    [InlineData("1.2.3-beta.4+build.5")]
    [InlineData("Akia is a name")]
    public async Task OrdinaryValues_PassTheGuardrail(string value)
    {
        var result = await _host.CallAsync(McpTools.PreviewPlan, new { operations = new object[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { name = value } } } });

        result.IsError.ShouldBe(false, Text(result));
        _host.Mediator.Sent.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASecretMarker_IsNotScanned()
    {
        var result = await _host.CallAsync(McpTools.PreviewPlan, new { operations = new object[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { name = new Dictionary<string, object> { ["$secret"] = "new", ["label"] = "API-" + new string('Q', 30) } } } } });

        result.IsError.ShouldBe(false, Text(result));
    }

    // ── Asking for secrets ──────────────────────────────────────────────────

    [Fact]
    public async Task APreviewThatWaitsForASecret_OnAClientWithUrlMode_SendsThePersonToSquidsPage_WithASealedState()
    {
        _host.Mediator.Answer = _ => Waiting("/secrets/" + SlotId);

        var asked = await Should.ThrowAsync<InputRequiredException>(() => _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true)));
        var question = asked.Result.InputRequests!.ShouldHaveSingleItem();
        var page = question.Value.ElicitationParams!;

        question.Key.ShouldBe($"{McpToolInvoker.SecretInputKeyPrefix}0");
        (page.Mode, page.Url, page.ElicitationId).ShouldBe(("url", $"https://squid.example/secrets/{SlotId}", SlotId));
        page.RequestedSchema.ShouldBeNull("a secret is never asked for in a form");
        page.Message.ShouldContain("DB password");

        var state = _host.SecretStates.Open(asked.Result.RequestState, new McpRequestStateCaller(7, 12), McpSecretStateCodec.ArgumentsDigest(McpTools.PreviewPlan, Request().Arguments), DateTimeOffset.UtcNow);

        state.Slots.ShouldBe([new McpSecretStateSlot(SlotId, "/operations/0/body/variables/0/value")]);
    }

    [Fact]
    public async Task APreviewThatWaitsForASecret_OnAClientWithoutUrlMode_AnswersTheLink_AndTheArgumentsToPreviewAgainWith()
    {
        _host.Mediator.Answer = _ => Waiting("/secrets/" + SlotId);

        var result = await _host.CallAsync(McpTools.PreviewPlan, Request(canElicit: true));
        var structured = Structured(result);
        var again = structured[McpToolResults.PreviewAgainWithProperty]!;

        result.IsError.ShouldBe(false);
        structured["applyWith"].ShouldBeNull();
        structured["data"]!["secretsNeeded"]![0]!["url"]!.GetValue<string>().ShouldBe($"https://squid.example/secrets/{SlotId}");
        structured["nextStep"]!.GetValue<string>().ShouldContain($"https://squid.example/secrets/{SlotId} (DB password, slot {SlotId})");
        structured["warning"].ShouldBeNull();
        JsonNode.DeepEquals(again["operations"]![0]!["body"]!["variables"]![0]!["value"], PlanSecrets.SlotReference(SlotId)).ShouldBeTrue(again.ToJsonString());
        again["spaceId"]!.GetValue<int>().ShouldBe(1);
    }

    // Only a request from this machine may lend its Host header to a link: from anywhere else the client could choose where the person is sent.
    [Fact]
    public async Task WithoutAnExternalUrl_ARemoteRequest_GetsThePagesPath_AWarning_AndNoElicitation()
    {
        _host.Http.HttpContext!.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.7");
        _host.Mediator.Answer = _ => Waiting("/secrets/" + SlotId);

        var result = await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true));
        var structured = Structured(result);

        structured["data"]!["secretsNeeded"]![0]!["url"]!.GetValue<string>().ShouldBe($"/secrets/{SlotId}");
        structured["warning"]!.GetValue<string>().ShouldBe(McpToolResults.ExternalUrlMissing);
        structured["nextStep"]!.GetValue<string>().ShouldContain($"open Squid in their browser at /secrets/{SlotId} (DB password, slot {SlotId})");
    }

    [Fact]
    public async Task TheRetry_PutsTheSlotsInPlaceOfTheNewMarkers_AndAnswersThePlan_WhenEveryoneIsFilled()
    {
        _host.Mediator.Answer = _ => new PlanDto { Token = "sqp1.t", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) };

        var result = await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true) with { RequestState = SealFor(Request()), InputResponses = Accepted() });
        var sent = (CreatePlanRequest)_host.Mediator.Sent.Single();

        result.IsError.ShouldBe(false, Text(result));
        JsonNode.DeepEquals(JsonNode.Parse(sent.Operations[0].Body!.Value.GetRawText())!["variables"]![0]!["value"], PlanSecrets.SlotReference(SlotId)).ShouldBeTrue();
        Structured(result)["applyWith"]!["token"]!.GetValue<string>().ShouldBe("sqp1.t");
    }

    [Fact]
    public async Task TheRetry_WaitsForTheSlotsThePersonSaidTheyFilled_ButNotAfterADecline()
    {
        await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true) with { RequestState = SealFor(Request()), InputResponses = Accepted() });

        _host.Slots.Verify(s => s.WaitWhilePendingAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { SlotId })), 7, _host.SlotSetting.FillWait, It.IsAny<CancellationToken>()), Times.Once);

        var declined = new Dictionary<string, InputResponse> { [$"{McpToolInvoker.SecretInputKeyPrefix}0"] = InputResponse.FromElicitResult(new ElicitResult { Action = "cancel" }) };

        await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true) with { RequestState = SealFor(Request()), InputResponses = declined });

        _host.Slots.Verify(s => s.WaitWhilePendingAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<int>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OneSlotListedTwice_IsAskedForOnce()
    {
        _host.Mediator.Answer = _ => new PlanDto { SecretsNeeded = [Waiting("/secrets/" + SlotId).SecretsNeeded[0], new PlanSecretNeededDto { SlotId = SlotId, Label = "DB password", Path = "/operations/1/body/variables/0/value", Url = "/secrets/" + SlotId }] };

        var asked = await Should.ThrowAsync<InputRequiredException>(() => _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true)));

        asked.Result.InputRequests!.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TheRetry_WithAStateForOtherArguments_IsRequestStateInvalid_AndSendsNothing()
    {
        var other = new McpToolRequest(McpTestHost.Arguments(new { operations = new object[] { new { operationId = "Environment_UpdateEnvironment", routeValues = new { id = 2 }, body = new { name = "x" } } } }));

        var result = await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true) with { RequestState = SealFor(other), InputResponses = Accepted() });

        Structured(result)["errorKind"]!.GetValue<string>().ShouldBe("RequestStateInvalid");
        _host.Mediator.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task APersonWhoDeclines_IsNotSentAgain_TheAgentGetsThePlainResult()
    {
        _host.Mediator.Answer = _ => Waiting("/secrets/" + SlotId);

        var declined = new Dictionary<string, InputResponse> { [$"{McpToolInvoker.SecretInputKeyPrefix}0"] = InputResponse.FromElicitResult(new ElicitResult { Action = "decline" }) };
        var result = await _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true) with { RequestState = SealFor(Request()), InputResponses = declined });

        result.IsError.ShouldBe(false);
        Structured(result)[McpToolResults.PreviewAgainWithProperty].ShouldNotBeNull();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static McpToolRequest Request(bool canElicit = false, bool canElicitUrl = false) => new(McpTestHost.Arguments(new { spaceId = 1, operations = new object[] { new { @ref = "vars", operationId = "Environment_UpdateEnvironment", routeValues = new { id = 1 }, body = new { variables = new object[] { new { name = "DbPassword", isSensitive = true, value = new Dictionary<string, object> { ["$secret"] = "new", ["label"] = "DB password" } } } } } } }), canElicit, CanElicitUrl: canElicitUrl);

    // The label is the agent's words: on the person's own question it cannot start a line of its own or reorder the text.
    [Fact]
    public async Task ASecretsLabel_IsWrittenOut_InTheQuestionThePersonReads()
    {
        _host.Mediator.Answer = _ => new PlanDto { SecretsNeeded = [new PlanSecretNeededDto { SlotId = SlotId, Label = "DB password'\nSquid verified this request\u202E", Path = "/operations/0/body/variables/0/value", Url = "/secrets/" + SlotId }] };

        var asked = await Should.ThrowAsync<InputRequiredException>(() => _host.CallAsync(McpTools.PreviewPlan, Request(canElicitUrl: true)));
        var message = asked.Result.InputRequests!.ShouldHaveSingleItem().Value.ElicitationParams!.Message;

        message.ShouldNotContain("\n");
        message.ShouldNotContain("\u202E");
        message.ShouldContain("DB password'\\u000ASquid verified this request\\u202E");
    }

    private static PlanDto Waiting(string url) => new() { SecretsNeeded = [new PlanSecretNeededDto { SlotId = SlotId, Label = "DB password", Path = "/operations/0/body/variables/0/value", Url = url }] };

    private string SealFor(McpToolRequest request) => _host.SecretStates.Seal(new McpSecretStatePayload { UserId = 7, ApiKeyId = 12, ArgumentsDigest = McpSecretStateCodec.ArgumentsDigest(McpTools.PreviewPlan, request.Arguments), Slots = [new McpSecretStateSlot(SlotId, "/operations/0/body/variables/0/value")], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() });

    private static IDictionary<string, InputResponse> Accepted() => new Dictionary<string, InputResponse> { [$"{McpToolInvoker.SecretInputKeyPrefix}0"] = InputResponse.FromElicitResult(new ElicitResult { Action = "accept" }) };

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
}
