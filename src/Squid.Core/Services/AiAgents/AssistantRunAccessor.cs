using Microsoft.AspNetCore.Http;

namespace Squid.Core.Services.AiAgents;

/// <summary>Set on <c>HttpContext.Features</c> by the assistant's tool executor: the run the call is made for.</summary>
public interface IAssistantRunFeature
{
    Guid RunId { get; }
}

/// <summary>The run feature of the assistant's synthetic request.</summary>
public sealed record AssistantRunFeature(Guid RunId) : IAssistantRunFeature;

/// <summary>The assistant run the current call is made for; null for any call that is not one the assistant makes for a run.</summary>
public interface IAssistantRunAccessor
{
    Guid? Current { get; }
}

/// <summary>Reads the run from the ambient <see cref="HttpContext"/> at the moment it is asked; without one it is null, and it never throws.</summary>
public sealed class HttpAssistantRunAccessor(IHttpContextAccessor httpContextAccessor) : IAssistantRunAccessor
{
    public Guid? Current => httpContextAccessor?.HttpContext?.Features.Get<IAssistantRunFeature>()?.RunId;
}
