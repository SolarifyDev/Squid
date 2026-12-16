using System.Linq;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

public class OpenAiChatModelClientTests
{
    private static readonly ModelToolDefinition Echo = new("echo", "Returns the text.", "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\"}},\"required\":[\"text\"]}");

    [Fact]
    public void Kind_IsPinned()
    {
        OpenAiChatModelClient.KindName.ShouldBe("openai-chat");
    }

    [Fact]
    public void Request_Golden_SystemUserToolsAndLimits()
    {
        var request = new ModelRequest { SystemPrompt = "Be brief.", Messages = [ModelMessage.FromUser("hi")], Tools = [Echo], MaxOutputTokens = 512 };

        OpenAiChatModelClient.BuildRequestJson("gpt-test", request).ShouldBeJson("""
        {"model":"gpt-test","messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"hi"}],"stream":true,"stream_options":{"include_usage":true},"max_tokens":512,
         "tools":[{"type":"function","function":{"name":"echo","description":"Returns the text.","parameters":{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}}}]}
        """);
    }

    [Fact]
    public void Request_Golden_AssistantToolCallsAndParallelToolResults()
    {
        var calls = new[] { new ModelToolCall("call_1", "echo", "{\"text\":\"a\"}"), new ModelToolCall("call_2", "echo", "{\"text\":\"b\"}") };
        var request = new ModelRequest
        {
            Messages = [ModelMessage.FromUser("go"), ModelMessage.FromAssistant(null, calls), ModelMessage.FromToolResult("call_1", "a"), ModelMessage.FromToolResult("call_2", "failed", isError: true), ModelMessage.FromAssistant("done")]
        };

        OpenAiChatModelClient.BuildRequestJson("m", request).ShouldBeJson("""
        {"model":"m","messages":[
          {"role":"user","content":"go"},
          {"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"echo","arguments":"{\"text\":\"a\"}"}},{"id":"call_2","type":"function","function":{"name":"echo","arguments":"{\"text\":\"b\"}"}}]},
          {"role":"tool","tool_call_id":"call_1","content":"a"},
          {"role":"tool","tool_call_id":"call_2","content":"failed"},
          {"role":"assistant","content":"done"}],
         "stream":true,"stream_options":{"include_usage":true}}
        """);
    }

    [Fact]
    public void Request_WithoutToolsOrLimit_OmitsThem()
    {
        var json = OpenAiChatModelClient.BuildRequestJson("m", new ModelRequest { Messages = [ModelMessage.FromUser("x")] });

        json.ShouldNotContain("tools");
        json.ShouldNotContain("max_tokens");
    }

    [Fact]
    public async Task TextOnlyTranscript_YieldsDeltas_ThenFinishedWithUsage()
    {
        var events = await Parse("""
        data: {"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}]}

        data: {"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":"Hello"},"finish_reason":null}]}

        data: {"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{"content":" there"},"finish_reason":null}]}

        data: {"id":"c1","object":"chat.completion.chunk","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

        data: {"id":"c1","object":"chat.completion.chunk","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":3,"total_tokens":14}}

        data: [DONE]

        """);

        events.OfType<ModelTextDelta>().Select(d => d.Text).ShouldBe(["Hello", " there"]);

        var finished = events.Finished();

        finished.Message.Text.ShouldBe("Hello there");
        finished.Message.ToolCalls.ShouldBeEmpty();
        finished.StopReason.ShouldBe(ModelStopReason.EndTurn);
        finished.Usage.ShouldBe(new ModelUsage(11, 3));
        events.Last().ShouldBeOfType<ModelFinished>();
    }

    [Fact]
    public async Task SingleToolCall_FragmentsAreAssembled_AndReportedBeforeFinished()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":[{"index":0,"id":"call_abc","type":"function","function":{"name":"echo","arguments":""}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"te"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"xt\":\"ping\"}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: {"choices":[],"usage":{"prompt_tokens":20,"completion_tokens":9}}

        data: [DONE]

        """);

        var call = events.OfType<ModelToolCallCompleted>().Single().Call;

        call.ShouldBe(new ModelToolCall("call_abc", "echo", "{\"text\":\"ping\"}"));
        events.IndexOf(events.OfType<ModelToolCallCompleted>().Single()).ShouldBeLessThan(events.IndexOf(events.Finished()));
        events.Finished().StopReason.ShouldBe(ModelStopReason.ToolUse);
        events.Finished().Message.ToolCalls.ShouldBe([call]);
        events.Finished().Usage.ShouldBe(new ModelUsage(20, 9));
    }

    [Fact]
    public async Task TwoParallelToolCalls_WithInterleavedFragments_AreKeptApartByIndex()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_a","type":"function","function":{"name":"echo","arguments":"{\"text\":"}},{"index":1,"id":"call_b","type":"function","function":{"name":"lookup","arguments":"{\"id\""}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"function":{"arguments":":42}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"one\"}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """);

        events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ShouldBe([new ModelToolCall("call_a", "echo", "{\"text\":\"one\"}"), new ModelToolCall("call_b", "lookup", "{\"id\":42}")]);
        events.Finished().Usage.ShouldBe(new ModelUsage(0, 0));
    }

    [Fact]
    public async Task ParallelCallsWithoutIndex_EachCompleteInOneChunk_StaySeparate()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_a","type":"function","function":{"name":"echo","arguments":"{\"text\":\"one\"}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_b","type":"function","function":{"name":"lookup","arguments":"{\"id\":42}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """);

        events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ShouldBe([new ModelToolCall("call_a", "echo", "{\"text\":\"one\"}"), new ModelToolCall("call_b", "lookup", "{\"id\":42}")]);
    }

    [Fact]
    public async Task CallsWithoutIndex_WhereTheSecondsArgumentsComeInPiecesWithNoId_AreNotMerged()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_a","function":{"name":"echo","arguments":"{\"text\":\"one\"}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_b","function":{"name":"lookup","arguments":"{\"id\""}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"function":{"arguments":":42}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """);

        events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ShouldBe([new ModelToolCall("call_a", "echo", "{\"text\":\"one\"}"), new ModelToolCall("call_b", "lookup", "{\"id\":42}")]);
    }

    [Fact]
    public async Task ARepeatedIdWithoutIndex_ContinuesTheSameCall()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_a","function":{"name":"echo","arguments":"{\"text\":"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"id":"call_a","function":{"arguments":"\"x\"}"}}]},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

        """);

        events.OfType<ModelToolCallCompleted>().Single().Call.ShouldBe(new ModelToolCall("call_a", "echo", "{\"text\":\"x\"}"));
    }

    [Fact]
    public async Task ReasoningContentDeltas_AreIgnored_NotAddedToTheText()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"role":"assistant","content":null,"reasoning_content":"let me think"},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{"content":"Answer","reasoning_content":null},"finish_reason":null}]}

        data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

        data: [DONE]

        """);

        events.OfType<ModelTextDelta>().Select(d => d.Text).ShouldBe(["Answer"]);
        events.Finished().Message.Text.ShouldBe("Answer");
    }

    [Fact]
    public async Task ToolCallWithEmptyArguments_BecomesAnEmptyObject_AndAGatewayThatSaysStopStillMeansToolUse()
    {
        var events = await Parse("""
        data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"c","function":{"name":"noop","arguments":""}}]},"finish_reason":"stop"}]}

        data: [DONE]

        """);

        events.OfType<ModelToolCallCompleted>().Single().Call.ArgumentsJson.ShouldBe("{}");
        events.Finished().StopReason.ShouldBe(ModelStopReason.ToolUse);
    }

    [Theory]
    [InlineData("length", ModelStopReason.MaxTokens)]
    [InlineData("content_filter", ModelStopReason.Other)]
    public async Task FinishReasons_AreMapped(string reason, ModelStopReason expected)
    {
        var events = await Parse($"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"x\"}},\"finish_reason\":\"{reason}\"}}]}}\n\ndata: [DONE]\n\n");

        events.Finished().StopReason.ShouldBe(expected);
    }

    [Fact]
    public async Task ErrorChunk_IsAServerError_WithoutItsMessage()
    {
        var ex = await Should.ThrowAsync<ModelServerErrorException>(() => Parse("data: {\"error\":{\"message\":\"secret-detail-canary\",\"type\":\"server_error\"}}\n\n"));

        ex.Message.ShouldNotContain("secret-detail");
    }

    [Theory]
    [InlineData("data: not json\n\n")]
    [InlineData("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c\",\"function\":{\"name\":\"echo\",\"arguments\":\"{broken\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n")]
    [InlineData("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c\",\"function\":{\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n")]
    [InlineData("data: {\"choices\":\"wrong\"}\n\n")]
    public async Task MalformedOrUnfinishedStreams_AreInvalidResponses(string transcript)
    {
        await Should.ThrowAsync<ModelResponseInvalidException>(() => Parse(transcript));
    }

    [Fact]
    public async Task AStreamThatEndsBeforeTheAnswerFinished_IsItsOwnFailure_SoItIsRetriedWhileAMalformedOneIsNot()
    {
        await Should.ThrowAsync<ModelStreamEndedEarlyException>(() => Parse("data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x\"},\"finish_reason\":null}]}\n\ndata: [DONE]\n\n"));
    }

    private static async Task<List<ModelStreamEvent>> Parse(string transcript)
    {
        var parser = new OpenAiChatStreamParser();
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
    public void Request_AnAssistantMessageWithNeitherTextNorToolCalls_IsLeftOut_SoAStoredEmptyAnswerNeverBreaksTheConversation()
    {
        var request = new ModelRequest { Messages = [ModelMessage.FromUser("first"), ModelMessage.FromAssistant(""), ModelMessage.FromAssistant(null), ModelMessage.FromUser("second")] };

        OpenAiChatModelClient.BuildRequestJson("m", request).ShouldBeJson("""
        {"model":"m","messages":[{"role":"user","content":"first"},{"role":"user","content":"second"}],"stream":true,"stream_options":{"include_usage":true}}
        """);
    }
}
