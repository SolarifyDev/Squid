using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>The providers cache a request by its prefix (tools, then system prompt, then the conversation), so what a run builds once it builds the same way for every call of the conversation.</summary>
public class AssistantRequestPrefixTests
{
    private static McpTool Tool(string name) => new(McpToolDefinition.NamedRead(name, name, "reads"), null, new Tool { Name = name, Description = $"does {name}", InputSchema = JsonSerializer.SerializeToElement(JsonDocument.Parse("""{"type":"object","properties":{"spaceId":{"type":"integer"},"name":{"type":"string"}},"required":["spaceId","name"]}""").RootElement) });

    private static IReadOnlyList<ModelToolDefinition> BuildTools() => AssistantModelTools.From([Tool("squid_call_read"), Tool("squid_describe_operation"), Tool("squid_get_context")]);

    private static ModelRequest Request(IReadOnlyList<ModelToolDefinition> tools, string system, params ModelMessage[] messages) => new() { SystemPrompt = system, Tools = tools, Messages = messages };

    [Fact]
    public void ToolsAndSystemPrompt_AreByteIdentical_BetweenTwoRequestsOfOneBuild_InBothFormats()
    {
        var first = Request(BuildTools(), AssistantSystemPrompt.For("Payments"), ModelMessage.FromUser("hi"));
        var second = Request(BuildTools(), AssistantSystemPrompt.For("Payments"), ModelMessage.FromUser("hi"), ModelMessage.FromAssistant("hello"), ModelMessage.FromUser("and now?"));

        Section(AnthropicModelClient.BuildRequestJson("m", first), "tools").ShouldBe(Section(AnthropicModelClient.BuildRequestJson("m", second), "tools"));
        Section(AnthropicModelClient.BuildRequestJson("m", first), "system").ShouldBe(Section(AnthropicModelClient.BuildRequestJson("m", second), "system"));

        var openAiFirst = JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson("m", first))!;
        var openAiSecond = JsonNode.Parse(OpenAiChatModelClient.BuildRequestJson("m", second))!;

        openAiFirst["tools"]!.ToJsonString().ShouldBe(openAiSecond["tools"]!.ToJsonString());
        openAiFirst["messages"]![0]!.ToJsonString().ShouldBe(openAiSecond["messages"]![0]!.ToJsonString(), "the system prompt is the first message");
    }

    [Fact]
    public void TheSystemPrompt_CarriesNothingThatChangesBetweenCalls()
    {
        AssistantSystemPrompt.For("Payments").ShouldBe(AssistantSystemPrompt.For("Payments"));
        AssistantSystemPrompt.For("Payments").ShouldNotMatch(@"\d{4}-\d{2}-\d{2}", "no date or time: it would change the cached prefix");
    }

    private static string Section(string json, string name) => JsonNode.Parse(json)![name]!.ToJsonString();
}
