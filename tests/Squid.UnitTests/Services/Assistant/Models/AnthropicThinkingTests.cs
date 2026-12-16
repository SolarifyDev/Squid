using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>
/// Thinking follows https://platform.claude.com/docs/en/build-with-claude/thinking : thinking blocks stream as <c>thinking_delta</c> events and close with one <c>signature_delta</c>; <c>redacted_thinking</c> arrives whole; within a
/// tool-use turn the blocks must be passed back complete and unmodified, before the text and tool_use blocks they accompanied; outside tool use earlier turns' thinking may be left out.
/// </summary>
public class AnthropicThinkingTests
{
    private const string Model = "claude-sonnet-5-5";

    private static readonly ModelToolDefinition Echo = new("echo", "Returns the text.", "{\"type\":\"object\"}");

    // The shape of https://platform.claude.com/docs/en/build-with-claude/thinking#streaming-thinking followed by a tool_use block.
    private const string ThinkingThenToolUse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_01","type":"message","role":"assistant","content":[],"model":"claude-sonnet-5-5","stop_reason":null,"usage":{"input_tokens":20,"output_tokens":3}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"I should call echo"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":" with ping."}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"EqQBCgIYAhIM-sig"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: content_block_start
        data: {"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"Calling it."}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":2}

        event: content_block_start
        data: {"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"toolu_1","name":"echo","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"text\":\"ping\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":3}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":40}}

        event: message_stop
        data: {"type":"message_stop"}

        """;

    private static async Task<List<ModelStreamEvent>> Parse(string transcript, string model = Model)
    {
        var parser = new AnthropicStreamParser(model);
        var events = new List<ModelStreamEvent>();

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript.Replace("\n        ", "\n").TrimStart()))
        {
            events.AddRange(parser.Feed(sse));

            if (parser.IsDone) break;
        }

        events.AddRange(parser.End());

        return events;
    }

    [Fact]
    public async Task ThinkingBlocks_AreKeptAsProviderState_WithTheirSignatures_AndAreNeverTheAnswerText()
    {
        var events = await Parse(ThinkingThenToolUse);
        var message = events.Finished().Message;

        events.OfType<ModelTextDelta>().Select(d => d.Text).ShouldBe(["Calling it."], "thinking text is not shown as the answer");
        message.Text.ShouldBe("Calling it.");
        message.ToolCalls.Single().ArgumentsJson.ShouldBe("{\"text\":\"ping\"}");
        message.ProviderState.Format.ShouldBe("anthropic");
        message.ProviderState.Model.ShouldBe(Model);
        message.ProviderState.Data.ShouldBeJson("""[{"type":"thinking","thinking":"I should call echo with ping.","signature":"EqQBCgIYAhIM-sig"},{"type":"redacted_thinking","data":"EmwKAhgBEgy-redacted"}]""");
    }

    [Fact]
    public async Task OmittedThinking_KeepsTheEmptyBlockAndItsSignature()
    {
        var events = await Parse("""
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"only-sig"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        events.Finished().Message.ProviderState.Data.ShouldBeJson("""[{"type":"thinking","thinking":"","signature":"only-sig"}]""");
    }

    [Fact]
    public async Task AnAnswerWithoutThinking_HasNoProviderState()
    {
        var events = await Parse("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        events.Finished().Message.ProviderState.ShouldBeNull();
    }

    [Fact]
    public async Task ThinkingThatIsLargerThanTheAnswerLimit_IsAnInvalidResponse_ItCountsTowardsTheSizeLimits()
    {
        var piece = new string('t', 512 * 1024);
        var transcript = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1}}}\n\nevent: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"\"}}\n\n"
            + string.Concat(Enumerable.Repeat($"event: content_block_delta\ndata: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"thinking_delta\",\"thinking\":\"{piece}\"}}}}\n\n", 5))
            + "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

        await Should.ThrowAsync<ModelResponseInvalidException>(() => Parse(transcript));
    }

    // ── Replay ──────────────────────────────────────────────────────────────

    private static ModelProviderState State(string format = "anthropic", string model = Model, string data = """[{"type":"thinking","thinking":"hmm","signature":"sig-1"}]""") => new(format, model, data);

    private static ModelMessage Thinking(string text, IReadOnlyList<ModelToolCall> calls = null, ModelProviderState state = null) => ModelMessage.FromAssistant(text, calls, state ?? State());

    private static JsonArray Messages(params ModelMessage[] messages) => JsonNode.Parse(AnthropicModelClient.BuildRequestJson(Model, new ModelRequest { Messages = messages, Tools = [Echo] }))!["messages"]!.AsArray();

    private static readonly ModelToolCall[] Ping = [new ModelToolCall("toolu_1", "echo", "{\"text\":\"ping\"}")];

    [Fact]
    public void InAToolUseTurn_TheThinkingBlocksGoBackFirst_UnmodifiedAndBeforeTheTextAndToolUse()
    {
        var messages = Messages(ModelMessage.FromUser("go"), Thinking("Calling it.", Ping), ModelMessage.FromToolResult("toolu_1", "ping"));

        messages[1]!["content"]!.ToJsonString().ShouldBeJson("""[{"type":"thinking","thinking":"hmm","signature":"sig-1"},{"type":"text","text":"Calling it."},{"type":"tool_use","id":"toolu_1","name":"echo","input":{"text":"ping"}}]""");
    }

    [Fact]
    public void RedactedThinking_GoesBackToo()
    {
        var state = State(data: """[{"type":"thinking","thinking":"a","signature":"s"},{"type":"redacted_thinking","data":"opaque"}]""");

        var messages = Messages(ModelMessage.FromUser("go"), Thinking(null, Ping, state), ModelMessage.FromToolResult("toolu_1", "ping"));

        messages[1]!["content"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()).ShouldBe(["thinking", "redacted_thinking", "tool_use"]);
    }

    [Fact]
    public void EveryAssistantMessageOfTheTurnInProgress_KeepsItsThinking()
    {
        var other = new[] { new ModelToolCall("toolu_2", "echo", "{}") };

        var messages = Messages(ModelMessage.FromUser("go"), Thinking(null, Ping), ModelMessage.FromToolResult("toolu_1", "a"), Thinking(null, other, State(data: """[{"type":"thinking","thinking":"b","signature":"sig-2"}]""")), ModelMessage.FromToolResult("toolu_2", "b"));

        messages[1]!["content"]![0]!["signature"]!.GetValue<string>().ShouldBe("sig-1");
        messages[3]!["content"]![0]!["signature"]!.GetValue<string>().ShouldBe("sig-2");
    }

    [Fact]
    public void ThinkingOfAnEarlierTurn_IsLeftOut_TheDocsAllowOmittingItOutsideTheToolUseTurnInProgress()
    {
        var messages = Messages(ModelMessage.FromUser("first"), Thinking(null, Ping), ModelMessage.FromToolResult("toolu_1", "ping"), Thinking("done"), ModelMessage.FromUser("second"));

        messages[1]!["content"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()).ShouldBe(["tool_use"]);
        messages[3]!["content"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()).ShouldBe(["text"]);
    }

    [Theory]
    [InlineData("openai-chat", Model)]
    [InlineData("anthropic", "another-model")]
    public void ForeignState_IsNeverSent_ItsFormatAndModelMustBeThoseOfTheRequest(string format, string model)
    {
        var messages = Messages(ModelMessage.FromUser("go"), Thinking("Calling it.", Ping, State(format, model)), ModelMessage.FromToolResult("toolu_1", "ping"));

        messages[1]!["content"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()).ShouldBe(["text", "tool_use"]);
    }

    [Fact]
    public void StateThatCannotBeRead_IsNotSent_AndDoesNotBreakTheRequest()
    {
        var messages = Messages(ModelMessage.FromUser("go"), Thinking("Calling it.", Ping, State(data: "not json")), ModelMessage.FromToolResult("toolu_1", "ping"));

        messages[1]!["content"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()).ShouldBe(["text", "tool_use"]);
    }

    [Fact]
    public void AMessageWithOnlyThinking_IsStillEmpty_AndLeftOut()
    {
        Thinking(null).IsEmptyAssistant.ShouldBeTrue();
    }
}
