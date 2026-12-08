using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squid.Core.Services.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// The guardrail on a tool call's arguments: a string that looks like a credential (a Squid API key, a private key block, a JWT, an AWS, GitHub,
/// Slack, Stripe or Google key) refuses the call before anything is sent, wherever it is in the arguments, since what an agent puts there has
/// passed through the model. Secrets go in through a slot instead (<c>{"$secret": "new"}</c>), so a <c>$secret</c> marker is skipped. The
/// patterns are prefixes and shapes that ids, hashes, versions and plan tokens never match. Only the argument's path and the kind are reported.
/// </summary>
public static partial class McpPlainSecretScanner
{
    private static readonly (string Kind, Regex Pattern)[] Patterns =
    [
        ("a Squid API key", SquidApiKey()),
        ("a private key", PrivateKey()),
        ("a JSON Web Token", Jwt()),
        ("an AWS access key", AwsAccessKey()),
        ("a GitHub token", GitHubToken()),
        ("a Slack token", SlackToken()),
        ("a Stripe secret key", StripeKey()),
        ("a Google API key", GoogleApiKey())
    ];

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
        JsonValue value when value.TryGetValue<string>(out var text) => KindOf(text) is { } kind ? (pointer, kind) : null,
        _ => null
    };

    private static string KindOf(string text) => Patterns.FirstOrDefault(p => p.Pattern.IsMatch(text)).Kind;

    [GeneratedRegex(@"\bAPI-[A-Z0-9]{26,}\b")]
    private static partial Regex SquidApiKey();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex Jwt();

    [GeneratedRegex(@"\b(AKIA|ASIA)[A-Z0-9]{16}\b")]
    private static partial Regex AwsAccessKey();

    [GeneratedRegex(@"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{22,})\b")]
    private static partial Regex GitHubToken();

    [GeneratedRegex(@"\bxox[abposr]-[A-Za-z0-9-]{10,}")]
    private static partial Regex SlackToken();

    [GeneratedRegex(@"\b[sr]k_live_[A-Za-z0-9]{16,}\b")]
    private static partial Regex StripeKey();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z_-]{35}\b")]
    private static partial Regex GoogleApiKey();
}
