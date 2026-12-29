namespace Squid.Core.Services.Security.Redaction.Exceptions;

/// <summary>The secrets of a text could not be told from the rest in time, so it must not be shown at all.</summary>
public sealed class RedactionTimedOutException(TimeSpan limit, Exception inner = null) : InvalidOperationException($"The secrets of a text could not be found within {limit.TotalSeconds:0.#} seconds", inner)
{
    public TimeSpan Limit { get; } = limit;
}
