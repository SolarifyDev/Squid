namespace Squid.Core.Services.Errors;

/// <summary>Tells an answer from a fault for work that is done without a request around it, by the one mapping every request is answered with.</summary>
public interface IRefusalReader
{
    /// <summary>What the caller would have been told, had the exception ended their own request; null for a fault of Squid itself (a 5xx), whose text is not for them.</summary>
    string Read(Exception exception);
}
