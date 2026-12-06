using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// The call a caller submitted, as opposed to the messages its handler sends in turn. Every message entering the pipe is
/// <see cref="Enter">entered</see> and <see cref="Exit">exited</see>; a message is submitted when it enters while no other message of the
/// same scope is in flight, or when it was declared submitted with <see cref="Submit"/>. Only a submitted message carries the
/// <see cref="Credentials"/> the caller sent; a nested one belongs to the submitted call around it and must not consume or check them.
/// </summary>
public interface IAgentCallContext : IScopedDependency
{
    /// <summary>What the caller sent with the call (the <c>Idempotency-Key</c> header); null outside an HTTP request, in a scope other than the request's own, or when nothing was sent.</summary>
    AgentCallCredentials Credentials { get; }

    /// <summary>
    /// Declares <paramref name="message"/> submitted before it is sent, for a driver that sends a caller's operations from inside its own handler (a
    /// plan's preview or apply): when it enters, it is submitted even though the driver's message is in flight, so it is gated as a top-level call.
    /// It carries <paramref name="credentials"/> (none when null), never the ones the caller sent with the driver's own call: those belong to the
    /// driver's message. Exiting it (or exiting it without it ever entering) clears the declaration.
    /// </summary>
    void Submit(object message, AgentCallCredentials credentials = null);

    /// <summary>The credentials <paramref name="message"/> carries: the ones it was declared with by <see cref="Submit"/>, else what the caller sent (<see cref="Credentials"/>).</summary>
    AgentCallCredentials CredentialsFor(object message);

    /// <summary>Records that <paramref name="message"/> is in flight and answers whether it is submitted. Entering the same instance again gives the same answer.</summary>
    bool Enter(object message);

    /// <summary>
    /// Whether <paramref name="message"/> is submitted, without recording anything: the answer it entered with while it is in flight, else the one
    /// <see cref="Enter"/> would give now. A message a handler sends in turn is not submitted; it belongs to the call around it.
    /// </summary>
    bool IsSubmitted(object message);

    /// <summary>Records that <paramref name="message"/> is no longer in flight, and clears its <see cref="Submit"/> declaration. Exiting a message that is not in flight does nothing else.</summary>
    void Exit(object message);

    /// <summary>
    /// Marks the call's answer as the replay of an earlier call with the same key (over HTTP the response carries <c>Idempotent-Replayed: true</c>),
    /// unless <paramref name="message"/> was declared by a driver with <see cref="Submit"/>: an operation of a resumed plan answering its first
    /// result does not make the apply call itself a replay.
    /// </summary>
    void MarkReplayed(object message);
}
