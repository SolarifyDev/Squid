using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>Pure rules for the settings: what a format and the limits allow, and when a stored key may be reused.</summary>
public static class AssistantModelSettingsRules
{
    public const int MaxModelLength = 255;
    public const int MaxEndpointLength = 2048;

    public static string NormalizeEndpoint(string endpoint) => (endpoint ?? string.Empty).Trim().TrimEnd('/');

    /// <summary>What is wrong with the settings, empty when they are fine. <paramref name="apiKey"/> is the key that would be used (typed or reused).</summary>
    public static List<string> Validate(AssistantModelFormatDescriptor format, string endpoint, string apiKey, string model, AssistantModelLimits limits)
    {
        var problems = new List<string>();

        problems.AddRange(CheckEndpoint(endpoint));
        problems.AddRange(CheckModel(model));

        if (format.Fields.Any(f => f.Key == "apiKey" && f.Required) && string.IsNullOrEmpty(apiKey))
            problems.Add("\"API key\" is required");

        problems.AddRange(CheckLimits(limits));

        return problems;
    }

    /// <summary>The key to use: a typed one, else the stored one, but only while the endpoint still has the origin it was stored for.</summary>
    public static string ResolveKey(string typedKey, string endpoint, AssistantModelSettings stored)
    {
        if (!string.IsNullOrWhiteSpace(typedKey)) return typedKey.Trim();

        if (string.IsNullOrEmpty(stored?.ApiKey)) return null;

        if (!SameOrigin(stored.Endpoint, endpoint)) throw new AssistantModelKeyNeedsReentryException();

        return stored.ApiKey;
    }

    public static bool SameOrigin(string left, string right)
    {
        return Uri.TryCreate(left, UriKind.Absolute, out var a) && Uri.TryCreate(right, UriKind.Absolute, out var b) && a.GetLeftPart(UriPartial.Authority).Equals(b.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> CheckEndpoint(string endpoint)
    {
        if (string.IsNullOrEmpty(endpoint)) return ["\"Endpoint\" is required"];

        if (endpoint.Length > MaxEndpointLength) return [$"\"Endpoint\" must be at most {MaxEndpointLength} characters"];

        var valid = Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query);

        return valid ? [] : ["\"Endpoint\" must be an http or https URL without credentials or a query string"];
    }

    private static IEnumerable<string> CheckModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return ["\"Model\" is required"];

        return model.Length > MaxModelLength ? [$"\"Model\" must be at most {MaxModelLength} characters"] : [];
    }

    private static IEnumerable<string> CheckLimits(AssistantModelLimits limits)
    {
        if (limits == null) return ["Limits are required"];

        return Range("Max concurrent conversations", limits.MaxConcurrentConversations, 1, 50)
            .Concat(Range("Max turns per run", limits.MaxTurnsPerRun, 1, 100))
            .Concat(Range("Max output tokens per turn", limits.MaxOutputTokensPerTurn, 64, 200000))
            .Concat(Range("Max run duration (seconds)", limits.MaxRunDurationSeconds, 10, 3600));
    }

    private static IEnumerable<string> Range(string label, int value, int min, int max) => value >= min && value <= max ? [] : [$"\"{label}\" must be between {min} and {max}"];
}
