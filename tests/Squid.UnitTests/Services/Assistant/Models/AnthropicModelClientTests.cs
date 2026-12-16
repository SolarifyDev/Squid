using System.Linq;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

public class AnthropicModelClientTests
{
    private static readonly ModelToolDefinition Echo = new("echo", "Returns the text.", "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}");

    [Fact]
    public void Kind_AndApiVersion_ArePinned()
    {
        AnthropicModelClient.KindName.ShouldBe("anthropic");
        AnthropicModelClient.ApiVersion.ShouldBe("2023-06-01");
    }

    [Theory]
    [InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://api.anthropic.com/", "https://api.anthropic.com/v1/messages")]
    [InlineData("https://gateway.example/anthropic/v1", "https://gateway.example/anthropic/v1/messages")]
    public void Url_IsBuiltFromTheBase(string endpoint, string expected)
    {
        AnthropicModelClient.BuildUrl(endpoint).ShouldBe(expected);
    }

    [Fact]
    public void Request_Golden_SystemToolsAndMaxTokens()
    {
        var request = new ModelRequest { SystemPrompt = "Be brief.", Messages = [ModelMessage.FromUser("hi")], Tools = [Echo], MaxOutputTokens = 300 };

        AnthropicModelClient.BuildRequestJson("claude-test", request).ShouldBeJson("""
        {"model":"claude-test","max_tokens":300,"stream":true,"system":"Be brief.","messages":[{"role":"user","content":"hi"}],
         "tools":[{"name":"echo","description":"Returns the text.","input_schema":{"type":"object","properties":{"text":{"type":"string"}}}}]}
        """);
    }

    [Fact]
    public void Request_Golden_ToolUseBlocks_AndParallelResultsFoldedIntoOneUserMessage()
    {
        var calls = new[] { new ModelToolCall("toolu_1", "echo", "{\"text\":\"a\"}"), new ModelToolCall("toolu_2", "echo", "{\"text\":\"b\"}") };
        var request = new ModelRequest
        {
            Messages = [ModelMessage.FromUser("go"), ModelMessage.FromAssistant("Calling.", calls), ModelMessage.FromToolResult("toolu_1", "a"), ModelMessage.FromToolResult("toolu_2", "boom", isError: true)]
        };

        AnthropicModelClient.BuildRequestJson("m", request).ShouldBeJson("""
        {"model":"m","max_tokens":16000,"stream":true,"messages":[
          {"role":"user","content":"go"},
          {"role":"assistant","content":[{"type":"text","text":"Calling."},{"type":"tool_use","id":"toolu_1","name":"echo","input":{"text":"a"}},{"type":"tool_use","id":"toolu_2","name":"echo","input":{"text":"b"}}]},
          {"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"a"},{"type":"tool_result","tool_use_id":"toolu_2","content":"boom","is_error":true}]}]}
        """);
    }

    // Recorded from https://platform.claude.com/docs/en/build-with-claude/streaming (text then tool_use).
    [Fact]
    public async Task DocsTranscript_TextThenToolUse_WithPingAndPartialJson()
    {
        var events = await Parse("""
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_014p7gG3wDgGV9EUtLvnow3U","type":"message","role":"assistant","model":"claude-opus-5","stop_sequence":null,"usage":{"input_tokens":472,"output_tokens":2},"content":[],"stop_reason":null}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: ping
        data: {"type": "ping"}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Okay"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":", let's check"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_01T1x1fJ34qAmk2tNTrN7Up6","name":"get_weather","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"location\":"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":" \"San"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":" Francisc"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"o,"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":" CA\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":89}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        events.OfType<ModelTextDelta>().Select(d => d.Text).ShouldBe(["Okay", ", let's check"]);

        var call = events.OfType<ModelToolCallCompleted>().Single().Call;

        call.ShouldBe(new ModelToolCall("toolu_01T1x1fJ34qAmk2tNTrN7Up6", "get_weather", "{\"location\": \"San Francisco, CA\"}"));

        var finished = events.Finished();

        finished.Message.Text.ShouldBe("Okay, let's check");
        finished.Message.ToolCalls.ShouldBe([call]);
        finished.StopReason.ShouldBe(ModelStopReason.ToolUse);
        finished.Usage.ShouldBe(new ModelUsage(472, 89));
    }

    [Fact]
    public async Task TwoToolUseBlocks_AreAssembledSeparately_AndThinkingBlocksAreIgnored()
    {
        var events = await Parse("""
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_a","name":"echo","input":{}}}

        event: content_block_start
        data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_b","name":"lookup","input":{}}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"text\":"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"id\":7}"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"x\"}"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: content_block_stop
        data: {"type":"content_block_stop","index":2}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":30}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ShouldBe([new ModelToolCall("toolu_a", "echo", "{\"text\":\"x\"}"), new ModelToolCall("toolu_b", "lookup", "{\"id\":7}")]);
        events.OfType<ModelTextDelta>().ShouldBeEmpty();
        events.Finished().Message.Text.ShouldBeNull();
    }

    [Theory]
    [InlineData("end_turn", ModelStopReason.EndTurn)]
    [InlineData("stop_sequence", ModelStopReason.EndTurn)]
    [InlineData("max_tokens", ModelStopReason.MaxTokens)]
    [InlineData("refusal", ModelStopReason.Other)]
    public async Task StopReasons_AreMapped(string reason, ModelStopReason expected)
    {
        var events = await Parse($"event: message_delta\ndata: {{\"type\":\"message_delta\",\"delta\":{{\"stop_reason\":\"{reason}\"}},\"usage\":{{\"output_tokens\":1}}}}\n\nevent: message_stop\ndata: {{\"type\":\"message_stop\"}}\n\n");

        events.Finished().StopReason.ShouldBe(expected);
    }

    [Theory]
    [InlineData("overloaded_error", typeof(ModelServerErrorException))]
    [InlineData("authentication_error", typeof(ModelUnauthorizedException))]
    [InlineData("rate_limit_error", typeof(ModelRateLimitedException))]
    [InlineData("not_found_error", typeof(ModelNotFoundException))]
    public async Task ErrorEvent_IsMappedByItsType_WithoutItsMessage(string type, Type expected)
    {
        var ex = await Should.ThrowAsync<ModelCallException>(() => Parse($"event: error\ndata: {{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"detail-must-not-leak\"}}}}\n\n"));

        ex.ShouldBeOfType(expected);
        ex.Message.ShouldNotContain("detail-must-not-leak");
    }

    [Theory]
    [InlineData("data: nope\n\n")]
    [InlineData("event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"echo\"}}\n\nevent: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{bad\"}}\n\nevent: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n")]
    public async Task TruncatedOrMalformedStreams_AreInvalidResponses(string transcript)
    {
        await Should.ThrowAsync<ModelResponseInvalidException>(() => Parse(transcript));
    }

    [Fact]
    public async Task AStreamThatEndsBeforeTheAnswerFinished_IsItsOwnFailure_SoItIsRetriedWhileAMalformedOneIsNot()
    {
        await Should.ThrowAsync<ModelStreamEndedEarlyException>(() => Parse("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{}}\n\n"));
    }

    private static async Task<List<ModelStreamEvent>> Parse(string transcript)
    {
        var parser = new AnthropicStreamParser();
        var events = new List<ModelStreamEvent>();

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript))
        {
            events.AddRange(parser.Feed(sse));

            if (parser.IsDone) break;
        }

        events.AddRange(parser.End());

        return events;
    }

    [Fact]
    public void Request_AnAssistantMessageWithNeitherTextNorToolCalls_IsLeftOut_SoAStoredEmptyAnswerNeverBreaksTheConversation()
    {
        var request = new ModelRequest { Messages = [ModelMessage.FromUser("first"), ModelMessage.FromAssistant(""), ModelMessage.FromAssistant(null), ModelMessage.FromUser("second")] };

        AnthropicModelClient.BuildRequestJson("m", request).ShouldBeJson("""
        {"model":"m","max_tokens":16000,"stream":true,"messages":[{"role":"user","content":"first"},{"role":"user","content":"second"}]}
        """);
    }
}
