using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

/// <summary>
/// The output limit is sent as <c>max_tokens</c>, the field DeepSeek documents (https://api-docs.deepseek.com/api/create-chat-completion) and Ollama accepts
/// (https://docs.ollama.com/api/openai-compatibility). OpenAI deprecated it and its reasoning models refuse it in favour of <c>max_completion_tokens</c>
/// (https://developers.openai.com/api/reference/resources/chat), which DeepSeek does not document. No one field serves both, so the settings' extra request fields swap it.
/// </summary>
public class OpenAiChatOutputLimitTests
{
    private static ModelRequest Request(int limit) => new() { Messages = [ModelMessage.FromUser("hi")], MaxOutputTokens = limit };

    [Fact]
    public void TheLimit_IsSentAsMaxTokens_ByDefault()
    {
        var body = JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson("deepseek-chat", Request(500)))!.AsObject();

        body["max_tokens"]!.GetValue<int>().ShouldBe(500);
        body.ContainsKey("max_completion_tokens").ShouldBeFalse();
    }

    [Fact]
    public void ForAnOpenAiReasoningModel_TheExtraRequestFields_SwapMaxTokensForMaxCompletionTokens()
    {
        var extra = JsonNode.Parse("{\"max_tokens\":null,\"max_completion_tokens\":500}")!.AsObject();

        var body = JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson("o4-mini", Request(500), extra))!.AsObject();

        body.ContainsKey("max_tokens").ShouldBeFalse("a reasoning model refuses max_tokens");
        body["max_completion_tokens"]!.GetValue<int>().ShouldBe(500);
        body["model"]!.GetValue<string>().ShouldBe("o4-mini");
    }

    [Fact]
    public void TheSwap_IsAllowedBySavedSettings_NeitherFieldIsOneTheAssistantOwns()
    {
        AssistantModelOptionCatalog.IsForbidden("max_tokens").ShouldBeFalse();
        AssistantModelOptionCatalog.IsForbidden("max_completion_tokens").ShouldBeFalse();

        AssistantModelOptionCatalog.Validate(new AssistantModelOptions { MaxOutputTokens = 500, ExtraRequestFields = System.Text.Json.JsonDocument.Parse("{\"max_tokens\":null,\"max_completion_tokens\":500}").RootElement }).ShouldBeEmpty();
    }

    [Fact]
    public void TheSettingsHelpText_SaysHowToSwapTheField_ForOpenAiReasoningModels()
    {
        var help = AssistantModelOptionCatalog.All.Single(o => o.Key == "maxOutputTokens").HelpText;

        help.ShouldContain("max_tokens");
        help.ShouldContain("max_completion_tokens");
        help.ShouldContain("\"max_tokens\": null");
        help.ShouldContain("OpenAI");
    }
}
