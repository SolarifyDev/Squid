using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// When and how long a failed model call is tried again. A call is tried again for what a moment later may fix: no connection, a lost one, a stream that ended early, a rate limit, a server that failed or is overloaded, and the two
/// statuses providers use for "ask again" (408, 409). Never for what asking again cannot fix: a key or a model the provider refuses, a request it refuses (400, 413, 422), a redirect, or an answer that breaks a size limit. The provider's
/// own advice wins where it gives one: <c>x-should-retry: false</c> stops a retry, <c>Retry-After</c> sets the wait (at most <see cref="MaxRetryAfter"/>), and <c>x-should-retry: true</c> allows a status not listed here.
/// </summary>
public static class AssistantModelRetry
{
    /// <summary>How many times one model call is tried again before its failure ends the run.</summary>
    public const int MaxRetries = 5;

    /// <summary>The first wait; it doubles with every retry up to <see cref="MaxBackoff"/>.</summary>
    public static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    /// <summary>The longest a provider's <c>Retry-After</c> is followed: a provider that asks for more is waited for this long.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(2);

    private static readonly int[] NeverRetried = [400, 401, 403, 404, 413, 422];

    private static readonly int[] AskAgain = [408, 409];

    public static bool CanRetry(Exception failure, int retry, CancellationToken ct) => retry <= MaxRetries && !ct.IsCancellationRequested && IsRetryable(failure);

    public static bool IsRetryable(Exception failure)
    {
        if (failure is not ModelCallException call || call.RetryAdvice?.ShouldRetry == false) return false;

        return failure switch
        {
            ModelRedirectedException or ModelUnauthorizedException or ModelNotFoundException => false,
            ModelResponseInvalidException { StatusCode: { } status } => !NeverRetried.Contains(status) && (AskAgain.Contains(status) || call.RetryAdvice?.ShouldRetry == true),
            ModelResponseInvalidException => false,
            _ => true
        };
    }

    /// <summary>The wait before retry number <paramref name="retry"/> (from 1): the provider's <c>Retry-After</c> when it sent one, else the exponential backoff with <paramref name="jitter"/> (from 0 up to, not including, 1) taking away up to half of it.</summary>
    public static TimeSpan WaitFor(Exception failure, int retry, double jitter)
    {
        if ((failure as ModelCallException)?.RetryAdvice?.RetryAfter is { } retryAfter) return retryAfter < MaxRetryAfter ? retryAfter : MaxRetryAfter;

        var backoff = Math.Min(BaseBackoff.TotalSeconds * Math.Pow(2, retry - 1), MaxBackoff.TotalSeconds);

        return TimeSpan.FromSeconds(backoff * (1 - jitter / 2));
    }

    /// <summary>A stable word for why the call is tried again, as <c>model.retrying</c> carries it.</summary>
    public static string ReasonOf(Exception failure) => failure switch
    {
        ModelRateLimitedException => "rate_limited",
        ModelServerErrorException => "server_error",
        ModelUnreachableException => "unreachable",
        ModelConnectionLostException => "connection_lost",
        ModelStreamEndedEarlyException => "stream_ended_early",
        ModelResponseInvalidException { StatusCode: 408 } => "request_timeout",
        ModelResponseInvalidException { StatusCode: 409 } => "conflict",
        _ => "server_error"
    };
}

/// <summary>How a run waits between two tries of a model call. A seam so a test does not wait in real time.</summary>
public interface IAssistantRetryPacing
{
    /// <summary>A number from 0 up to, not including, 1.</summary>
    double Jitter();

    /// <summary>Waits; ends early with <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    Task DelayAsync(TimeSpan wait, CancellationToken ct);
}

public sealed class AssistantRetryPacing : IAssistantRetryPacing
{
    public double Jitter() => Random.Shared.NextDouble();

    public Task DelayAsync(TimeSpan wait, CancellationToken ct) => Task.Delay(wait, ct);
}
