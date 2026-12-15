namespace Squid.Core.Services.Assistant.Settings.Exceptions;

/// <summary>The assistant cannot be enabled: the last successful connection test was not of exactly these settings (or there was none).</summary>
public sealed class AssistantModelNotTestedException() : InvalidOperationException("The assistant cannot be enabled until a connection test has passed for exactly this endpoint, format, model and key. Run the connection test, then save again")
{
    public const string ErrorKind = "AssistantModelNotTested";
}
