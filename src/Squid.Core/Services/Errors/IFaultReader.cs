namespace Squid.Core.Services.Errors;

/// <summary>Says of a fault of Squid itself what every canonical route would say of it, for work that reports a failure inside its own answer.</summary>
public interface IFaultReader
{
    /// <summary>The words for a fault (a 5xx): Squid's own, and nothing of what a database or a library said. Null for a refusal, whose own text is what the caller has to put right.</summary>
    string Read(Exception exception);
}
