using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.Extensions.Options;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Security;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.AiAgents;

/// <summary>
/// The one response-shaping step of REST answers to an AI agent: the answer is written with the API's own JSON options plus
/// <see cref="SecretJson.MaskForAgents"/>, so every secret is masked (a value the caller needs to act on excepted) whatever endpoint answered.
/// MCP results take the same modifier (<c>McpJson</c>). Runs last, for every result; an answer to anyone else is not touched at all.
/// </summary>
public sealed class AgentAnswerMaskingFilter(IOptions<JsonOptions> json) : IAlwaysRunResultFilter, IOrderedFilter
{
    private readonly Lazy<SystemTextJsonOutputFormatter> _formatter = new(() => new SystemTextJsonOutputFormatter(ForAgents(json.Value.JsonSerializerOptions)));

    public int Order => int.MaxValue;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is not ObjectResult { Value: not null } result || HttpCallerOriginAccessor.Resolve(context.HttpContext) == CallerOrigin.None) return;

        result.Formatters.Clear();
        result.Formatters.Add(_formatter.Value);
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }

    /// <summary><paramref name="options"/> as they are, plus <see cref="SecretJson.MaskForAgents"/>.</summary>
    public static JsonSerializerOptions ForAgents(JsonSerializerOptions options) => new(options) { TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(SecretJson.MaskForAgents) };
}
