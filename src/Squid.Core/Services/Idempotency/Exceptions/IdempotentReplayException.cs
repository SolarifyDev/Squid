namespace Squid.Core.Services.Idempotency.Exceptions;

/// <summary>
/// Control flow, not a failure: the request already completed with this key, so the handler must not run again and <see cref="Response"/> is the
/// answer. Thrown before the handler and caught by the idempotency pipe step itself, which answers with the response; it never leaves the pipe.
/// </summary>
public sealed class IdempotentReplayException(object response) : Exception("The request already completed with this idempotency key; its response is replayed")
{
    public object Response { get; } = response;
}
