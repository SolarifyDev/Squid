using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>Arguments that are not a JSON object never end a run and never reach the stored conversation: the call keeps <c>{}</c> and carries the error the model is told.</summary>
public class ModelToolArgumentsTests
{
    [Theory]
    [InlineData("{\"text\":\"ping\"}")]
    [InlineData("{\"a\":{\"b\":[1,2,{\"c\":null}]}}")]
    [InlineData("{}")]
    public void ValidObject_IsKeptAsWritten_WithNoError(string raw)
    {
        var call = ModelToolArguments.ToCall("c1", "echo", raw);

        call.ArgumentsJson.ShouldBe(raw);
        call.ArgumentsError.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NoArguments_AreAnEmptyObject_WithNoError(string raw)
    {
        var call = ModelToolArguments.ToCall("c1", "echo", raw);

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldBeNull();
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("{\"text\":")]
    [InlineData("{\"text\":\"unterminated")]
    [InlineData("not json at all")]
    [InlineData("[1,2]")]
    [InlineData("\"a string\"")]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("{} trailing")]
    public void ArgumentsThatAreNotAJsonObject_BecomeAnEmptyObject_AndTheModelIsToldSo(string raw)
    {
        var call = ModelToolArguments.ToCall("c1", "echo", raw);

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldContain("echo");
        call.ArgumentsError.ShouldContain("not valid JSON");
        call.ArgumentsError.ShouldNotContain(raw.Length > 4 ? raw : "\u0000", Case.Sensitive, "what the model wrote is not echoed back wholesale");
        JsonNode.Parse(call.ArgumentsJson).ShouldBeOfType<JsonObject>();
    }

    // Half of a pair that stands for one character: valid JSON, and yet no text that can be read or sent back.
    [Theory]
    [InlineData("{\"a\":\"\\ud83d\"}")]
    [InlineData("{\"a\":[{\"b\":\"\\ude00x\"}]}")]
    [InlineData("{\"\\ud83d\":1}")]
    public void HalfACharacter_IsAnError_AndNoException(string raw)
    {
        var call = ModelToolArguments.ToCall("c1", "echo", raw);

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldContain("half a character");
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"x\":{\"a\":1,\"a\":2}}")]
    [InlineData("{\"x\":[{\"k\":1,\"k\":1}]}")]
    public void DuplicateKeys_AreHandledLikeInvalidJson_NotLeftToThrowLaterInTheToolRun(string raw)
    {
        var call = ModelToolArguments.ToCall("c1", "echo", raw);

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldContain("not valid JSON");
        call.ArgumentsError.ShouldContain("twice");
    }

    [Fact]
    public void ADuplicateKeyInDifferentObjects_IsNotADuplicate()
    {
        ModelToolArguments.ToCall("c1", "echo", "{\"a\":{\"k\":1},\"b\":{\"k\":2}}").ArgumentsError.ShouldBeNull();
    }

    [Fact]
    public async Task OpenAiParser_InvalidArguments_DoNotEndTheRun_TheCallCarriesTheError()
    {
        var events = await ParseOpenAi("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c\",\"function\":{\"name\":\"echo\",\"arguments\":\"{broken\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n");

        var call = events.Finished().Message.ToolCalls.Single();

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldContain("not valid JSON");
        events.OfType<ModelToolCallCompleted>().Single().Call.ShouldBe(call);
    }

    [Fact]
    public async Task OpenAiParser_ADuplicateKey_IsHandledTheSameWay()
    {
        var events = await ParseOpenAi("data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c\",\"function\":{\"name\":\"echo\",\"arguments\":\"{\\\"a\\\":1,\\\"a\\\":2}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n");

        events.Finished().Message.ToolCalls.Single().ArgumentsError.ShouldContain("twice");
    }

    [Fact]
    public async Task AnthropicParser_InvalidArguments_DoNotEndTheRun_TheCallCarriesTheError()
    {
        var parser = new AnthropicStreamParser();
        var events = new List<ModelStreamEvent>();
        var transcript = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":3}}}\n\n"
            + "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t\",\"name\":\"echo\"}}\n\n"
            + "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{bad\"}}\n\n"
            + "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n"
            + "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":4}}\n\n"
            + "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript)) events.AddRange(parser.Feed(sse));

        events.AddRange(parser.End());

        var call = events.Finished().Message.ToolCalls.Single();

        call.ArgumentsJson.ShouldBe("{}");
        call.ArgumentsError.ShouldContain("not valid JSON");
    }

    [Fact]
    public void BothRequestBuilders_CanBuildAConversationHoldingSuchACall()
    {
        var call = ModelToolArguments.ToCall("c1", "echo", "{\"a\":1,\"a\":2}");
        var request = new ModelRequest { Messages = [ModelMessage.FromUser("go"), ModelMessage.FromAssistant(null, [call]), ModelMessage.FromToolResult("c1", call.ArgumentsError, true)] };

        Should.NotThrow(() => AnthropicModelClient.BuildRequestJson("m", request));
        Should.NotThrow(() => OpenAiChatModelClient.BuildRequestJson("m", request));
    }

    [Fact]
    public void TheErrorField_SurvivesTheStoredFormat_AndAnOldStoredCallLoadsWithoutIt()
    {
        var call = ModelToolArguments.ToCall("c1", "echo", "{bad");
        var stored = JsonSerializer.Serialize(ModelMessage.FromAssistant(null, [call]));

        JsonSerializer.Deserialize<ModelMessage>(stored).ToolCalls.Single().ArgumentsError.ShouldBe(call.ArgumentsError);
        JsonSerializer.Deserialize<ModelMessage>("{\"Role\":1,\"Text\":null,\"ToolCalls\":[{\"Id\":\"c\",\"Name\":\"echo\",\"ArgumentsJson\":\"{}\"}],\"ToolCallId\":null,\"IsError\":false}").ToolCalls.Single().ArgumentsError.ShouldBeNull();
    }

    private static async Task<List<ModelStreamEvent>> ParseOpenAi(string transcript)
    {
        var parser = new OpenAiChatStreamParser();
        var events = new List<ModelStreamEvent>();

        foreach (var sse in await ModelStreamTestSupport.ReadSseAsync(transcript))
        {
            events.AddRange(parser.Feed(sse));

            if (parser.IsDone) break;
        }

        events.AddRange(parser.End());

        return events;
    }
}
