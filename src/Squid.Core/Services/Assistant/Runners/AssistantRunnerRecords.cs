using Squid.Message.Models.Assistant.Runners;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>A paired computer as stored. <see cref="Online"/> is decided by the database's clock: seen within <see cref="AssistantRunnerLimits.OnlineWindow"/>, and not revoked.</summary>
public sealed record AssistantRunnerRecord(Guid Id, int UserId, string Name, string Platform, string Version, string TokenHash, string HarnessesJson, DateTimeOffset CreatedDate, DateTimeOffset? LastSeenDate, DateTimeOffset? RevokedDate, bool Online)
{
    public bool Revoked => RevokedDate != null;
}

/// <summary>Who a runner token authenticated as.</summary>
public sealed record AssistantRunnerIdentity(Guid RunnerId, int UserId, string Name);

/// <summary>The harnesses of a runner, parsed from what it reported.</summary>
public static class AssistantRunnerHarnesses
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static List<AssistantRunnerHarnessDto> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<AssistantRunnerHarnessDto>>(json, Json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IEnumerable<AssistantRunnerHarnessDto> harnesses) => System.Text.Json.JsonSerializer.Serialize(harnesses, Json);

    public static AssistantRunnerHarnessDto Find(string json, string harness) => Parse(json).FirstOrDefault(h => string.Equals(h.Id, harness, StringComparison.Ordinal));

    /// <summary>What a runner reported, cut to what is storable: at most <see cref="AssistantRunnerLimits.MaxHarnesses"/> harnesses, every text short and without control characters.</summary>
    public static List<AssistantRunnerHarnessDto> Clean(IEnumerable<AssistantRunnerHarnessDto> reported) => (reported ?? []).Where(h => !string.IsNullOrWhiteSpace(h?.Id)).Take(AssistantRunnerLimits.MaxHarnesses).Select(h => new AssistantRunnerHarnessDto { Id = Short(h.Id), DisplayName = Short(h.DisplayName ?? h.Id), Version = Short(h.Version), Ready = h.Ready, Problem = h.Ready ? null : Short(h.Problem) }).ToList();

    public static string Short(string text)
    {
        if (text == null) return null;

        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();

        return clean.Length > AssistantRunnerLimits.MaxNameLength ? clean[..AssistantRunnerLimits.MaxNameLength] : clean;
    }
}
