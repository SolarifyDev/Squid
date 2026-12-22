using System.Linq;
using Squid.Core.Services.Assistant.Models;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models.Live;

/// <summary>
/// The test-only inputs of the live model check, read from standard provider-style variables (they are not Squid product configuration):
/// LIVE_MODEL_FORMAT (openai-chat | anthropic), LIVE_MODEL_ENDPOINT (as typed on the settings page; the format's default when empty),
/// LIVE_MODEL_NAME, LIVE_MODEL_API_KEY and the optional LIVE_MODEL_RECORD_DIR. Without a key or a format the live tests do nothing.
/// </summary>
internal sealed class LiveModelSettings
{
    public const string FormatVar = "LIVE_MODEL_FORMAT";
    public const string EndpointVar = "LIVE_MODEL_ENDPOINT";
    public const string NameVar = "LIVE_MODEL_NAME";
    public const string ApiKeyVar = "LIVE_MODEL_API_KEY";
    public const string RecordDirVar = "LIVE_MODEL_RECORD_DIR";

    public string Format { get; private init; }
    public string Endpoint { get; private init; }
    public string Model { get; private init; }
    public string ApiKey { get; private init; }
    public string RecordDir { get; private init; }

    /// <summary>Null when the check is not asked for (no key or no format), so the caller returns immediately.</summary>
    public static LiveModelSettings FromEnvironment()
    {
        var key = Read(ApiKeyVar);
        var format = Read(FormatVar);

        if (key == null || format == null) return null;

        return new LiveModelSettings { Format = format, ApiKey = key, Model = Read(NameVar), Endpoint = Read(EndpointVar), RecordDir = Read(RecordDirVar) };
    }

    public ModelConnection ToConnection(IModelClient client)
    {
        if (Model == null) throw new InvalidOperationException($"{NameVar} is required when {ApiKeyVar} is set");

        return new ModelConnection(Endpoint ?? DefaultEndpoint(client), ApiKey, Model, TimeSpan.FromSeconds(60));
    }

    private static string DefaultEndpoint(IModelClient client) => client.Describe().Fields.First(f => f.Key == "endpoint").Default;

    private static string Read(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
