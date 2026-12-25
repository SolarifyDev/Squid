using System.Linq;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using Squid.Api.AiAgents;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Services.Security;

/// <summary>Both ways an answer reaches an AI agent take the masking rule: a REST result (the filter) and an MCP tool result (<c>McpJson</c>).</summary>
public class AgentAnswerMaskingFilterTests
{
    [Fact]
    public void AnAgentsRestAnswer_IsWrittenWithTheMaskingFormatter()
    {
        var result = new OkObjectResult(Answer());

        Filter().OnResultExecuting(Context(result, CallerOrigin.Mcp));

        result.Formatters.Count.ShouldBe(1);
        var formatter = result.Formatters[0].ShouldBeOfType<SystemTextJsonOutputFormatter>();
        JsonSerializer.Serialize(Answer(), formatter.SerializerOptions).ShouldNotContain("raw-key");
    }

    [Fact]
    public void AnyoneElsesRestAnswer_IsNotTouched()
    {
        var result = new OkObjectResult(Answer());

        Filter().OnResultExecuting(Context(result, CallerOrigin.None));

        result.Formatters.ShouldBeEmpty();
    }

    [Fact]
    public void TheFilter_RunsAfterEveryOtherResultFilter()
    {
        Filter().Order.ShouldBe(int.MaxValue);
    }

    [Fact]
    public void AnMcpToolResult_IsMasked_InItsStructuredContentAndItsText()
    {
        var result = McpToolResults.Success(Answer(), 100_000);

        result.StructuredContent!.Value.GetRawText().ShouldNotContain("raw-key");
        string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)).ShouldNotContain("raw-key");
        result.StructuredContent!.Value.GetProperty("data").GetProperty("apiKey").GetString().ShouldBe(EndpointSecretFields.MaskedValue);
    }

    private static AgentAnswerMaskingFilter Filter() => new(Options.Create(new JsonOptions()));

    private static CreateUserApiKeyResponse Answer() => new() { Data = new CreateUserApiKeyResponseData { Id = 1, ApiKey = "raw-key" } };

    private static ResultExecutingContext Context(IActionResult result, CallerOrigin origin)
    {
        var http = new DefaultHttpContext();

        if (origin != CallerOrigin.None) http.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(origin));

        return new ResultExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], result, new object());
    }
}
