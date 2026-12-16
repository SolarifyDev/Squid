using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// Identifies what a connection test checked: format, endpoint, model and key and the extra request fields when there are any. Saving with the assistant enabled needs the stored fingerprint of the last
/// passing test to equal the one of the settings being saved, so changing any of them invalidates the test. The value is encrypted where it is stored.
/// </summary>
public static class AssistantModelFingerprint
{
    public static string Compute(string format, ModelConnection connection)
    {
        var text = string.Join('\n', Parts(format, connection));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    // The extra request fields are sent to the model, so they are part of what was tested. They only count when there are some, so a connection without any keeps the fingerprint it always had.
    private static IEnumerable<string> Parts(string format, ModelConnection connection)
    {
        yield return format;
        yield return connection.Endpoint;
        yield return connection.Model;
        yield return connection.ApiKey ?? string.Empty;

        if (connection.ExtraRequestFields is { Count: > 0 } extra) yield return $"extraRequestFields:{Canonical(extra)}";
    }

    // The same fields must give the same text however they were written or stored: the jsonb column reorders an object's members, so they are sorted (arrays keep their order, which is meaning).
    private static string Canonical(JsonObject fields) => Sorted(fields).ToJsonString();

    private static JsonNode Sorted(JsonNode node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new KeyValuePair<string, JsonNode>(p.Key, p.Value == null ? null : Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(item => item == null ? null : Sorted(item)).ToArray()),
        _ => node.DeepClone()
    };
}
