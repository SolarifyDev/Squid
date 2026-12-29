using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Security;

namespace Squid.Api.Mcp;

/// <summary>
/// The guardrail on a tool call's arguments: a string that looks like a credential (a Squid API key, a private key block, a JWT, an AWS, GitHub,
/// Slack, Stripe or Google key) refuses the call before anything is sent, wherever it is in the arguments, since what an agent puts there has
/// passed through the model. Secrets go in through a slot instead (<c>{"$secret": "new"}</c>), so a <c>$secret</c> marker is skipped. The
/// patterns are those of <see cref="PlainSecretPatterns"/>. Only the argument's path and the kind are reported.
/// </summary>
public static class McpPlainSecretScanner
{
    /// <summary>The first argument that looks like a secret, by its JSON pointer, and what it looks like; null when none does.</summary>
    public static (string Argument, string LooksLike)? Find(IDictionary<string, JsonElement> arguments)
    {
        foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            if (Find(JsonSerializer.SerializeToNode(value), $"/{name}") is { } found) return found;
        }

        return null;
    }

    private static (string, string)? Find(JsonNode node, string pointer) => node switch
    {
        JsonObject marker when PlanSecrets.IsSecret(marker) => null,
        JsonObject obj => obj.Select(p => Find(p.Value, $"{pointer}/{p.Key}")).FirstOrDefault(f => f != null),
        JsonArray array => array.Select((item, i) => Find(item, $"{pointer}/{i}")).FirstOrDefault(f => f != null),
        JsonValue value when value.TryGetValue<string>(out var text) => PlainSecretPatterns.KindOf(text) is { } kind ? (pointer, kind) : null,
        _ => null
    };
}
