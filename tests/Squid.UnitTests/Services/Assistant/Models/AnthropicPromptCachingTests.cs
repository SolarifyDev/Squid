using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>
/// Prompt caching follows https://platform.claude.com/docs/en/build-with-claude/prompt-caching : one top-level <c>cache_control</c> field makes the API put the breakpoint on the last cacheable block and move it forward as the
/// conversation grows, so the tools, the system prompt and the conversation so far are read from the cache on the next call. <c>input_tokens</c> there excludes what was read from or written to the cache.
/// </summary>
public class AnthropicPromptCachingTests
{
    private static readonly ModelToolDefinition Echo = new("echo", "Returns the text.", "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}}}");

    private static ModelRequest Request(params ModelMessage[] messages) => new() { SystemPrompt = "Be brief.", Messages = messages, Tools = [Echo] };

    [Fact]
    public void EveryRequest_AsksForAutomaticCaching_WithOneTopLevelField()
    {
        var body = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request(ModelMessage.FromUser("hi"))))!;

        body["cache_control"]!.ToJsonString().ShouldBe("{\"type\":\"ephemeral\"}");
        AnthropicModelClient.CacheControlField.ShouldBe("cache_control");
    }

    [Fact]
    public void ForAGatewayThatRejectsTheField_TheExtraRequestFields_CanRemoveIt()
    {
        var extra = JsonNode.Parse("{\"cache_control\":null}")!.AsObject();

        var body = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request(ModelMessage.FromUser("hi")), extra))!;

        body.AsObject().ContainsKey("cache_control").ShouldBeFalse();
        body["system"]!.GetValue<string>().ShouldBe("Be brief.", "nothing else of the body changes");
    }

    [Fact]
    public void TheExtraRequestFields_CanAlsoSetTheOneHourLifetime_ByMergingIntoTheField()
    {
        var extra = JsonNode.Parse("{\"cache_control\":{\"ttl\":\"1h\"}}")!.AsObject();

        var body = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request(ModelMessage.FromUser("hi")), extra))!;

        body["cache_control"]!.ToJsonString().ShouldBe("{\"type\":\"ephemeral\",\"ttl\":\"1h\"}");
    }

    [Fact]
    public void ToolsAndSystemPrompt_AreByteIdentical_BetweenTwoRequestsOfOneConversation()
    {
        var first = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request(ModelMessage.FromUser("hi"))))!;
        var second = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request(ModelMessage.FromUser("hi"), ModelMessage.FromAssistant("hello"), ModelMessage.FromUser("more"))))!;

        first["tools"]!.ToJsonString().ShouldBe(second["tools"]!.ToJsonString());
        first["system"]!.ToJsonString().ShouldBe(second["system"]!.ToJsonString());
    }

    [Fact]
    public async Task Usage_CountsCacheReadsAndWrites_IntoTheInputTokens()
    {
        var finished = await Finish("""
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":17,"cache_creation_input_tokens":1370,"cache_read_input_tokens":6300,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":9}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        finished.Usage.ShouldBe(new ModelUsage(17 + 1370 + 6300, 9), "the stored total means all input tokens: input_tokens excludes what was cached");
    }

    [Fact]
    public async Task Usage_TakesTheCumulativeFiguresOfMessageDelta_WhenItCarriesThem()
    {
        var finished = await Finish("""
        event: message_start
        data: {"type":"message_start","message":{"usage":{"input_tokens":3,"cache_creation_input_tokens":0,"cache_read_input_tokens":0,"output_tokens":1}}}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"input_tokens":10,"cache_creation_input_tokens":20,"cache_read_input_tokens":300,"output_tokens":7}}

        event: message_stop
        data: {"type":"message_stop"}

        """);

        finished.Usage.ShouldBe(new ModelUsage(330, 7));
    }

    [Fact]
    public async Task Usage_WithoutAnyCacheFields_IsJustTheInputTokens()
    {
        var finished = await Finish("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":12}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":2}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

        finished.Usage.ShouldBe(new ModelUsage(12, 2));
    }

    private static async Task<ModelFinished> Finish(string transcript)
    {
        var parser = new AnthropicStreamParser();
        var events = new List<ModelStreamEvent>();

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript.Replace("\n        ", "\n").TrimStart()))
        {
            events.AddRange(parser.Feed(sse));

            if (parser.IsDone) break;
        }

        events.AddRange(parser.End());

        return events.Finished();
    }
}
