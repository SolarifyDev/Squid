namespace Squid.Message.Models.Assistant;

/// <summary>Where and how a model client reaches a model. Holds the API key in memory only: never serialize or log it.</summary>
public sealed record ModelConnection(string Endpoint, string ApiKey, string Model, TimeSpan RequestTimeout)
{
    public override string ToString() => $"{Endpoint} ({Model})";
}
