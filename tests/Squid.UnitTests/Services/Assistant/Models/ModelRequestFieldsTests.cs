using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>The settings' extra request fields are merged into the body the way a JSON merge patch is: objects merge, anything else replaces, null removes; the members the assistant owns are never touched.</summary>
public class ModelRequestFieldsTests
{
    private static JsonObject Obj(string json) => JsonNode.Parse(json).AsObject();

    private static ModelRequest Request() => new() { SystemPrompt = "Be brief.", Messages = [ModelMessage.FromUser("hi")], MaxOutputTokens = 512 };

    [Fact]
    public void AFieldIsAdded_OrReplaced()
    {
        ModelRequestFields.Merge(Obj("{\"a\":1,\"b\":2}"), Obj("{\"b\":3,\"c\":[1]}")).ToJsonString().ShouldBe("{\"a\":1,\"b\":3,\"c\":[1]}");
    }

    [Fact]
    public void ANullValue_RemovesTheField()
    {
        ModelRequestFields.Merge(Obj("{\"a\":1,\"b\":2}"), Obj("{\"b\":null,\"missing\":null}")).ToJsonString().ShouldBe("{\"a\":1}");
    }

    [Fact]
    public void AnObject_IsMergedIntoTheBodysOwn_NotReplacingIt()
    {
        var merged = ModelRequestFields.Merge(Obj("{\"stream_options\":{\"include_usage\":true,\"x\":1}}"), Obj("{\"stream_options\":{\"x\":null,\"y\":2}}"));

        merged.ToJsonString().ShouldBe("{\"stream_options\":{\"include_usage\":true,\"y\":2}}");
    }

    [Theory]
    [InlineData("model")]
    [InlineData("messages")]
    [InlineData("system")]
    [InlineData("tools")]
    [InlineData("stream")]
    public void WhatTheAssistantOwns_IsLeftAsItIs_EvenIfSavedSettingsNameIt(string member)
    {
        var body = Obj($"{{\"{member}\":\"mine\"}}");

        ModelRequestFields.Merge(body, Obj($"{{\"{member}\":\"theirs\"}}")).ToJsonString().ShouldBe($"{{\"{member}\":\"mine\"}}");
        ModelRequestFields.Merge(body, Obj($"{{\"{member}\":null}}")).ToJsonString().ShouldBe($"{{\"{member}\":\"mine\"}}");
    }

    [Fact]
    public void NoExtraFields_ChangeNothing()
    {
        ModelRequestFields.Merge(Obj("{\"a\":1}"), null).ToJsonString().ShouldBe("{\"a\":1}");
        ModelRequestFields.Merge(Obj("{\"a\":1}"), new JsonObject()).ToJsonString().ShouldBe("{\"a\":1}");
    }

    [Fact]
    public void TheExtraFields_AreNotChangedByBeingMerged_SoOneConnectionServesManyRequests()
    {
        var extra = Obj("{\"thinking\":{\"type\":\"enabled\"}}");

        ModelRequestFields.Merge(Obj("{}"), extra);
        ModelRequestFields.Merge(Obj("{}"), extra);

        extra.ToJsonString().ShouldBe("{\"thinking\":{\"type\":\"enabled\"}}");
    }

    [Fact]
    public void OpenAiRequest_CarriesTheExtraFields_AndTheOutputLimitOnlyWhenSet()
    {
        var json = JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson("m", Request(), Obj("{\"reasoning_effort\":\"high\",\"max_tokens\":null}"))).AsObject();

        json["reasoning_effort"].GetValue<string>().ShouldBe("high");
        json.ContainsKey("max_tokens").ShouldBeFalse("an extra field that is null removes what the request set");
        json["model"].GetValue<string>().ShouldBe("m");
        OpenAiChatModelClient.BuildRequestJson("m", new ModelRequest { Messages = [ModelMessage.FromUser("hi")] }).ShouldNotContain("max_tokens");
    }

    [Fact]
    public void AnthropicRequest_CarriesTheExtraFields_AndAlwaysAnOutputLimit()
    {
        var json = JsonNode.Parse(AnthropicModelClient.BuildRequestJson("m", Request() with { MaxOutputTokens = 0 }, Obj("{\"thinking\":{\"type\":\"enabled\",\"budget_tokens\":8000}}"))).AsObject();

        json["thinking"]["budget_tokens"].GetValue<int>().ShouldBe(8000);
        json["max_tokens"].GetValue<int>().ShouldBe(16000, "Anthropic requires one, and the default is 16000");
        AnthropicModelClient.DefaultMaxOutputTokens.ShouldBe(16000);
    }

    // The seam: the merge is only worth anything if the clients call it with the connection's fields on the way to the wire.
    [Theory]
    [InlineData("openai-chat")]
    [InlineData("anthropic")]
    public async Task EveryFormat_PostsTheConnectionsExtraFields_ToTheEndpoint(string format)
    {
        string sent = null;
        var handler = new CapturingHandler(async request =>
        {
            sent = await request.Content.ReadAsStringAsync();

            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new System.Net.Http.StringContent(format == "anthropic" ? AnthropicAnswer : OpenAiAnswer) };
        });
        var http = new ModelHttp(new FixedFactory(handler));
        IModelClient client = format == "anthropic" ? new AnthropicModelClient(http) : new OpenAiChatModelClient(http);
        var connection = new ModelConnection("https://model.example/v1", "k", "m", null) { ExtraRequestFields = Obj("{\"reasoning_effort\":\"high\",\"model\":\"hijack\"}") };

        await foreach (var _ in client.StreamAsync(connection, Request(), CancellationToken.None)) { }

        var body = JsonNode.Parse(sent).AsObject();

        body["reasoning_effort"].GetValue<string>().ShouldBe("high");
        body["model"].GetValue<string>().ShouldBe("m", "the extra fields cannot change the model");
    }

    private const string OpenAiAnswer = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    private const string AnthropicAnswer = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1}}}\n\nevent: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    private sealed class FixedFactory(System.Net.Http.HttpMessageHandler handler) : Squid.Core.Services.Http.IModelHttpClientFactory
    {
        public System.Net.Http.HttpClient Create() => new(handler, disposeHandler: false);
    }

    private sealed class CapturingHandler(Func<System.Net.Http.HttpRequestMessage, Task<System.Net.Http.HttpResponseMessage>> respond) : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct) => respond(request);
    }
}
