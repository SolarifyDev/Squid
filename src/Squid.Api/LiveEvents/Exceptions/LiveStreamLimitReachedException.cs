namespace Squid.Api.LiveEvents.Exceptions;

/// <summary>The person has as many streams open on this server as one person may. Mapped to HTTP 429; whoever asked reads the work now and then instead.</summary>
public sealed class LiveStreamLimitReachedException(int limit) : InvalidOperationException($"You already follow {limit} things live on this server. Close one first, or read this one without following it.")
{
    public const string ErrorKind = "LiveStreamLimitReached";

    public const int RetryAfterSeconds = 30;
}
