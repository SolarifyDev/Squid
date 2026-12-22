using System.Text.Json.Nodes;

namespace Squid.Message.Models.Assistant;

/// <summary>
/// Where and how a model client reaches a model. Holds the API key in memory only: never serialize or log it. <see cref="RequestTimeout"/> is null for a run (it ends only when it finishes,
/// is stopped, or the connection breaks; its own time limit, when set, is the run's); <see cref="ExtraRequestFields"/> is merged into the request body and <see cref="MaxOutputTokens"/> is the output limit to send.
/// </summary>
public sealed record ModelConnection(string Endpoint, string ApiKey, string Model, TimeSpan? RequestTimeout)
{
    public JsonObject ExtraRequestFields { get; init; }

    public int? MaxOutputTokens { get; init; }

    public override string ToString() => $"{Endpoint} ({Model})";
}
