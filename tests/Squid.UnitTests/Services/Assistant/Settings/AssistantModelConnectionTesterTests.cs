using System.Linq;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelConnectionTesterTests
{
    private const string Key = "test-key-not-real";

    private static readonly ModelConnection Connection = new("https://a.example", Key, "m", TimeSpan.FromSeconds(5));
    private readonly AssistantModelConnectionTester _tester = new();

    [Fact]
    public async Task ModelThatCallsTheTool_PassesBothChecks()
    {
        var result = await _tester.TestAsync(new FakeModelClient("f", FakeModelClient.CallsEcho), Connection, CancellationToken.None);

        result.Passed.ShouldBeTrue();
        result.Checks.Select(c => c.Name).ShouldBe([AssistantModelConnectionTester.ConnectionCheckName, AssistantModelConnectionTester.ToolCallCheckName]);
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
    }

    [Fact]
    public async Task TheProbe_OffersOnlyTheEchoTool_AndAsksForIt()
    {
        var request = default(ModelRequest);
        var client = new Mock<Squid.Core.Services.Assistant.Models.IModelClient>();

        client.Setup(c => c.StreamAsync(It.IsAny<ModelConnection>(), It.IsAny<ModelRequest>(), It.IsAny<CancellationToken>())).Callback<ModelConnection, ModelRequest, CancellationToken>((_, r, _) => request = r).Returns(new FakeModelClient("f", FakeModelClient.CallsEcho).StreamAsync(Connection, null, CancellationToken.None));

        await _tester.TestAsync(client.Object, Connection, CancellationToken.None);

        request.Tools.ShouldHaveSingleItem().Name.ShouldBe("echo");
        request.Messages.ShouldHaveSingleItem().Text.ShouldContain("echo");
        request.MaxOutputTokens.ShouldBeGreaterThan(0);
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
    public async Task ACallerCancellation_IsNotAFailedCheck()
    {
        await Should.ThrowAsync<OperationCanceledException>(() => _tester.TestAsync(new FakeModelClient("f", _ => throw new OperationCanceledException()), Connection, CancellationToken.None));
    }
}
