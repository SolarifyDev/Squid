using System.Linq;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelConnectionTesterTests
{
    private const string Key = "test-key-not-real";

    private static readonly ModelConnection Connection = new("https://a.example", Key, "m", TimeSpan.FromSeconds(5));
    private readonly FakeContextProbe _probe = new();
    private readonly AssistantModelConnectionTester _tester;

    public AssistantModelConnectionTesterTests()
    {
        _tester = new AssistantModelConnectionTester(_probe);
    }

    [Fact]
    public async Task ModelThatCallsTheTool_PassesAllThreeChecks()
    {
        var result = await _tester.TestAsync(new FakeModelClient("f", FakeModelClient.CallsEcho), Connection, CancellationToken.None);

        result.Passed.ShouldBeTrue();
        result.Checks.Select(c => c.Name).ShouldBe([AssistantModelConnectionTester.ConnectionCheckName, AssistantModelConnectionTester.ToolCallCheckName, AssistantModelConnectionTester.ContextCheckName]);
        result.Checks.ShouldAllBe(c => c.Passed && c.Suggestion == null);
    }

    [Fact]
    public async Task ModelThatAnswersWithoutCallingTheTool_FailsOnlyTheToolCheck_WithAFix()
    {
        var result = await _tester.TestAsync(new FakeModelClient("f", FakeModelClient.OnlyText), Connection, CancellationToken.None);

        result.Passed.ShouldBeFalse();
        result.Checks[0].Passed.ShouldBeTrue();
        result.Checks[1].Passed.ShouldBeFalse();
        result.Checks[1].Suggestion.ShouldContain("pick a model that supports tool calling");
        result.Checks[2].Passed.ShouldBeFalse();
        _probe.Reads.ShouldBe(0, "the context is not read when the model cannot call tools");
    }

    [Fact]
    public async Task TheProbe_OffersOnlyTheEchoTool_AndAsksForIt()
    {
        var request = default(ModelRequest);
        var client = new Mock<Squid.Core.Services.Assistant.Models.IModelClient>();

        client.Setup(c => c.StreamAsync(It.IsAny<ModelConnection>(), It.IsAny<ModelRequest>(), It.IsAny<CancellationToken>())).Callback<ModelConnection, ModelRequest, CancellationToken>((_, r, _) => request ??= r).Returns(() => new FakeModelClient("f", FakeModelClient.CallsEcho).StreamAsync(Connection, null, CancellationToken.None));

        await _tester.TestAsync(client.Object, Connection, CancellationToken.None);

        request.Tools.ShouldHaveSingleItem().Name.ShouldBe("echo");
        request.Messages.ShouldHaveSingleItem().Text.ShouldContain("echo");
        request.MaxOutputTokens.ShouldBe(0, "no output limit set: the probe sends what a run would, which is nothing");
    }

    [Fact]
    public async Task TheProbes_SendTheOutputLimitAndExtraFieldsOfTheConnection_ToEveryRequest()
    {
        var requests = new List<ModelRequest>();
        var connections = new List<ModelConnection>();
        var client = new Mock<Squid.Core.Services.Assistant.Models.IModelClient>();
        var connection = Connection with { MaxOutputTokens = 2000, ExtraRequestFields = System.Text.Json.Nodes.JsonNode.Parse("{\"reasoning_effort\":\"low\"}").AsObject() };

        client.Setup(c => c.StreamAsync(It.IsAny<ModelConnection>(), It.IsAny<ModelRequest>(), It.IsAny<CancellationToken>())).Callback<ModelConnection, ModelRequest, CancellationToken>((c, r, _) => { connections.Add(c); requests.Add(r); }).Returns(() => new FakeModelClient("f", FakeModelClient.CallsEcho).StreamAsync(Connection, null, CancellationToken.None));

        await _tester.TestAsync(client.Object, connection, CancellationToken.None);

        requests.Count.ShouldBe(2, "the tool-calling probe and the context turn");
        requests.ShouldAllBe(r => r.MaxOutputTokens == 2000);
        connections.ShouldAllBe(c => c.ExtraRequestFields != null && c.ExtraRequestFields["reasoning_effort"].ToString() == "low");
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailedCall_FailsTheConnectionCheck_WithItsReasonAndAFix_AndNeverTheKey(Exception failure, string suggestionPart)
    {
        var result = await _tester.TestAsync(new FakeModelClient("f", _ => throw failure), Connection, CancellationToken.None);

        result.Passed.ShouldBeFalse();
        result.Checks[0].Passed.ShouldBeFalse();
        result.Checks[0].Reason.ShouldBe(failure.Message);
        result.Checks[0].Suggestion.ShouldContain(suggestionPart);
        result.Checks[1].Passed.ShouldBeFalse();
        result.Checks[2].Passed.ShouldBeFalse();
        _probe.Reads.ShouldBe(0);
        System.Text.Json.JsonSerializer.Serialize(result).ShouldNotContain(Key);
    }

    public static IEnumerable<object[]> Failures() =>
    [
        [new ModelUnauthorizedException(401), "API key"],
        [new ModelNotFoundException(), "model name"],
        [new ModelRateLimitedException(), "quota"],
        [new ModelServerErrorException(502), "status page"],
        [new ModelUnreachableException("the request timed out"), "firewall"],
        [new ModelResponseInvalidException("HTTP 400", 400), "wire format"]
    ];

    [Fact]
    public async Task TheContextCheck_SendsTheToolsResultBackToTheModel_AsATurnThatHoldsTheCallAndItsResult()
    {
        var requests = new List<ModelRequest>();
        var client = new Mock<Squid.Core.Services.Assistant.Models.IModelClient>();

        client.Setup(c => c.StreamAsync(It.IsAny<ModelConnection>(), It.IsAny<ModelRequest>(), It.IsAny<CancellationToken>())).Callback<ModelConnection, ModelRequest, CancellationToken>((_, r, _) => requests.Add(r)).Returns(() => new FakeModelClient("f", FakeModelClient.CallsEcho).StreamAsync(Connection, null, CancellationToken.None));

        var result = await _tester.TestAsync(client.Object, Connection, CancellationToken.None);

        result.Checks[2].Passed.ShouldBeTrue(result.Checks[2].Reason);
        _probe.Reads.ShouldBe(1);

        var turn = requests.Last();

        turn.Messages.Select(m => m.Role.ToString()).ShouldBe(["User", "Assistant", "ToolResult"]);
        turn.Messages[1].ToolCalls.ShouldHaveSingleItem().Name.ShouldBe("squid_get_context");
        turn.Messages[2].ToolCallId.ShouldBe(turn.Messages[1].ToolCalls[0].Id);
        turn.Messages[2].Text.ShouldContain("caller");
        turn.Tools.ShouldHaveSingleItem().Name.ShouldBe("squid_get_context");
    }

    [Fact]
    public async Task AContextReadThatFails_FailsOnlyTheThirdCheck_WithItsReason()
    {
        var tester = new AssistantModelConnectionTester(new FakeContextProbe(new ContextProbeResult(false, null, "You are not a member of any space, so there was nothing to read.")));

        var result = await tester.TestAsync(new FakeModelClient("f", FakeModelClient.CallsEcho), Connection, CancellationToken.None);

        result.Passed.ShouldBeFalse();
        result.Checks[0].Passed.ShouldBeTrue();
        result.Checks[1].Passed.ShouldBeTrue();
        result.Checks[2].Passed.ShouldBeFalse();
        result.Checks[2].Reason.ShouldContain("not a member of any space");
    }

    [Fact]
    public async Task AModelThatFailsTheContextTurn_FailsOnlyTheThirdCheck()
    {
        var calls = 0;
        var client = new FakeModelClient("f", c => ++calls == 1 ? FakeModelClient.CallsEcho(c) : throw new ModelRateLimitedException());

        var result = await _tester.TestAsync(client, Connection, CancellationToken.None);

        result.Checks[1].Passed.ShouldBeTrue();
        result.Checks[2].Passed.ShouldBeFalse();
        result.Checks[2].Suggestion.ShouldContain("quota");
    }

    [Fact]
    public async Task ACallerCancellation_IsNotAFailedCheck()
    {
        await Should.ThrowAsync<OperationCanceledException>(() => _tester.TestAsync(new FakeModelClient("f", _ => throw new OperationCanceledException()), Connection, CancellationToken.None));
    }
}
