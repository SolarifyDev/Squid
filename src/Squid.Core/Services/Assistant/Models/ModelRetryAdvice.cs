using System.Net.Http.Headers;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>What a provider's response said about trying again: how long to wait (<c>Retry-After</c>, in seconds or as a date) and whether to (<c>x-should-retry</c>). Either is null when the response did not say.</summary>
public sealed record ModelRetryAdvice(TimeSpan? RetryAfter, bool? ShouldRetry)
{
    public const string ShouldRetryHeader = "x-should-retry";

    public static ModelRetryAdvice Read(HttpResponseMessage response)
    {
        var advice = new ModelRetryAdvice(ReadRetryAfter(response.Headers.RetryAfter), ReadShouldRetry(response.Headers));

        return advice.RetryAfter == null && advice.ShouldRetry == null ? null : advice;
    }

    private static TimeSpan? ReadRetryAfter(RetryConditionHeaderValue header)
    {
        if (header?.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;

        if (header?.Date is { } date) return date - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero;

        return null;
    }

    private static bool? ReadShouldRetry(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues(ShouldRetryHeader, out var values)) return null;

        var value = values.FirstOrDefault()?.Trim();

        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)) return true;

        return string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ? false : null;
    }
}
