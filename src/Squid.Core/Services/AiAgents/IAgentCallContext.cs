using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// The call a caller submitted, as opposed to the messages its handler sends in turn. Every message entering the pipe is
/// <see cref="Enter">entered</see> and <see cref="Exit">exited</see>; a message is submitted when it enters while no other message of the
/// same scope is in flight. Only a submitted message carries the <see cref="Credentials"/> the caller sent; a nested one belongs to the
/// submitted call around it and must not consume or check them.
/// </summary>
public interface IAgentCallContext : IScopedDependency
{
    /// <summary>What the caller sent with the call (the <c>Idempotency-Key</c> header); null outside an HTTP request, in a scope other than the request's own, or when nothing was sent.</summary>
    AgentCallCredentials Credentials { get; }

    /// <summary>Records that <paramref name="message"/> is in flight and answers whether it is submitted. Entering the same instance again gives the same answer.</summary>
    bool Enter(object message);

    /// <summary>Records that <paramref name="message"/> is no longer in flight. Exiting a message that is not in flight does nothing.</summary>
    void Exit(object message);

    /// <summary>Marks the call's answer as the replay of an earlier call with the same key; over HTTP the response carries <c>Idempotent-Replayed: true</c>.</summary>
    void MarkReplayed();
}
