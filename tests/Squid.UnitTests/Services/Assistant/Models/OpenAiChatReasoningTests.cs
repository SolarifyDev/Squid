using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>
/// DeepSeek's thinking mode (https://api-docs.deepseek.com/guides/thinking_mode , https://api-docs.deepseek.com/api/create-chat-completion): the answer streams <c>delta.reasoning_content</c> before <c>content</c>, and with tools
/// the <c>reasoning_content</c> must be passed back in all subsequent requests or the API answers 400. Its usage follows the same page: <c>prompt_tokens</c> equals the cache hit plus the cache miss tokens.
/// </summary>
public class OpenAiChatReasoningTests
{
    private const string Model = "deepseek-chat";

    private static readonly ModelToolDefinition Echo = new("echo", "Returns the text.", "{\"type\":\"object\"}");

    private const string ReasoningThenToolCall = """
        data: {"id":"1","object":"chat.completion.chunk","model":"deepseek-chat","choices":[{"index":0,"delta":{"role":"assistant","content":null,"reasoning_content":""},"finish_reason":null}]}

        data: {"id":"1","choices":[{"index":0,"delta":{"content":null,"reasoning_content":"The user wants "},"finish_reason":null}]}

        data: {"id":"1","choices":[{"index":0,"delta":{"content":null,"reasoning_content":"the echo tool."},"finish_reason":null}]}

        data: {"id":"1","choices":[{"index":0,"delta":{"content":"Calling it."},"finish_reason":null}]}

        data: {"id":"1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"echo","arguments":"{\"text\":\"ping\"}"}}]},"finish_reason":null}]}

        data: {"id":"1","choices":[{"index":0,"delta":{"content":""},"finish_reason":"tool_calls"}]}

        data: {"id":"1","choices":[],"usage":{"prompt_tokens":100,"completion_tokens":20,"prompt_cache_hit_tokens":80,"prompt_cache_miss_tokens":20}}

        data: [DONE]

        """;

    private static async Task<List<ModelStreamEvent>> Parse(string transcript, string model = Model)
    {
        var parser = new OpenAiChatStreamParser(model);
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
    public async Task ReasoningContent_IsKeptAsProviderState_AndIsNeverTheAnswerText()
    {
        var events = await Parse(ReasoningThenToolCall);
        var message = events.Finished().Message;

        events.OfType<ModelTextDelta>().Select(d => d.Text).ShouldBe(["Calling it."], "thinking text is not shown as the answer");
        message.Text.ShouldBe("Calling it.");
        message.ProviderState.Format.ShouldBe("openai-chat");
        message.ProviderState.Model.ShouldBe(Model);
        message.ProviderState.Data.ShouldBeJson("""{"reasoning_content":"The user wants the echo tool."}""");
        events.Finished().Usage.ShouldBe(new ModelUsage(100, 20), "prompt_tokens already counts the cache hits and misses");
    }

    [Fact]
    public async Task AnAnswerWithoutReasoning_HasNoProviderState()
    {
        var events = await Parse("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hi\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");

        events.Finished().Message.ProviderState.ShouldBeNull();
    }

    [Fact]
    public async Task EmptyReasoning_IsNotState()
    {
        var events = await Parse("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hi\",\"reasoning_content\":\"\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n");

        events.Finished().Message.ProviderState.ShouldBeNull();
    }

    [Fact]
    public async Task ReasoningLargerThanTheAnswerLimit_IsAnInvalidResponse_ItCountsTowardsTheSizeLimits()
    {
        var piece = new string('r', 512 * 1024);
        var chunk = $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"reasoning_content\":\"{piece}\"}},\"finish_reason\":null}}]}}\n\n";
        var transcript = string.Concat(Enumerable.Repeat(chunk, 5)) + "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

        await Should.ThrowAsync<ModelResponseInvalidException>(() => Parse(transcript));
    }

    // ── Replay ──────────────────────────────────────────────────────────────

    private static ModelProviderState State(string reasoning = "thought", string format = "openai-chat", string model = Model) => new(format, model, new JsonObject { ["reasoning_content"] = reasoning }.ToJsonString());

    private static JsonArray Messages(params ModelMessage[] messages) => JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson(Model, new ModelRequest { Messages = messages, Tools = [Echo] }))!["messages"]!.AsArray();

    private static readonly ModelToolCall[] Ping = [new ModelToolCall("call_1", "echo", "{}")];

    [Fact]
    public void EveryAssistantMessageWithReasoning_SendsItBack_AcrossUserTurns_AsDeepSeekRequiresWithTools()
    {
        var messages = Messages(ModelMessage.FromUser("first"), ModelMessage.FromAssistant(null, Ping, State("one")), ModelMessage.FromToolResult("call_1", "r"), ModelMessage.FromAssistant("done", null, State("two")), ModelMessage.FromUser("second"));

        messages[1]!["reasoning_content"]!.GetValue<string>().ShouldBe("one");
        messages[3]!["reasoning_content"]!.GetValue<string>().ShouldBe("two");
        messages[1]!["tool_calls"]!.AsArray().Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("anthropic", Model)]
    [InlineData("openai-chat", "gpt-5")]
    public void ForeignState_IsNeverSent_ItsFormatAndModelMustBeThoseOfTheRequest(string format, string model)
    {
        var messages = Messages(ModelMessage.FromUser("go"), ModelMessage.FromAssistant("hi", null, State(format: format, model: model)));

        messages[1]!.AsObject().ContainsKey("reasoning_content").ShouldBeFalse();
    }

    [Fact]
    public void StateThatCannotBeRead_IsNotSent_AndDoesNotBreakTheRequest()
    {
        var messages = Messages(ModelMessage.FromUser("go"), ModelMessage.FromAssistant("hi", null, new ModelProviderState("openai-chat", Model, "[1,2")));

        messages[1]!.AsObject().ContainsKey("reasoning_content").ShouldBeFalse();
    }
}
