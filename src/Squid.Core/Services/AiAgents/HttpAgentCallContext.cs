using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Idempotency;
using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// <see cref="IAgentCallContext"/> over the ambient HTTP request. The credentials belong to the first scope that reads them in a request (the
/// request's own scope): a child scope a handler begins while the request is in flight sees the same <see cref="HttpContext"/>, but its
/// messages are part of the call already submitted, so it reads none.
/// </summary>
public sealed class HttpAgentCallContext(IHttpContextAccessor httpContextAccessor = null) : IAgentCallContext
{
    private static readonly object OwnerItemKey = new();

    private readonly Dictionary<object, bool> _inFlight = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<object> _declared = new(ReferenceEqualityComparer.Instance);
    private Lazy<AgentCallCredentials> _credentials;

    public AgentCallCredentials Credentials => (_credentials ??= new Lazy<AgentCallCredentials>(() => ReadCredentials(httpContextAccessor?.HttpContext))).Value;

    public bool Enter(object message)
    {
        lock (_inFlight)
        {
            if (_inFlight.TryGetValue(message, out var submitted)) return submitted;

            submitted = _inFlight.Count == 0 || _declared.Contains(message);
            _inFlight[message] = submitted;

            return submitted;
        }
    }

    public void Submit(object message)
    {
        lock (_inFlight) _declared.Add(message);
    }

    public void Exit(object message)
    {
        lock (_inFlight)
        {
            _inFlight.Remove(message);
            _declared.Remove(message);
        }
    }

    public void MarkReplayed()
    {
        if (httpContextAccessor?.HttpContext is { } context) context.Response.Headers[IdempotencyHeaders.Replayed] = "true";
    }

    private AgentCallCredentials ReadCredentials(HttpContext context)
    {
        if (context == null || !ClaimOwnership(context)) return null;

        return context.Request.Headers.TryGetValue(IdempotencyHeaders.Key, out var key) ? new AgentCallCredentials(key.ToString()) : null;
    }

    private bool ClaimOwnership(HttpContext context)
    {
        lock (context.Items)
        {
            if (context.Items.TryGetValue(OwnerItemKey, out var owner)) return ReferenceEquals(owner, this);

            context.Items[OwnerItemKey] = this;

            return true;
        }
    }
}
