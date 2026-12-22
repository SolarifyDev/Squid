using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>The one jsonb column that holds every optional setting: unset settings are left out, and a setting this version does not know is ignored, so a new one needs no migration and no mapping.</summary>
public static class AssistantModelOptionsJson
{
    public const string Empty = "{}";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string Serialize(AssistantModelOptions options) => JsonSerializer.Serialize(AssistantModelOptionCatalog.Normalize(options), Json);

    public static AssistantModelOptions Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new AssistantModelOptions();

        try
        {
            return JsonSerializer.Deserialize<AssistantModelOptions>(json, Json) ?? new AssistantModelOptions();
        }
        catch (JsonException)
        {
            return new AssistantModelOptions();
        }
    }
}
