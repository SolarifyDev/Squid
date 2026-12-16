using Squid.Message.Models.Assistant.Runners;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>A paired computer as stored. <see cref="Online"/> is decided by the database's clock: seen within <see cref="AssistantRunnerLimits.OnlineWindow"/>, and not revoked.</summary>
public sealed record AssistantRunnerRecord(Guid Id, int UserId, string Name, string Platform, string Version, string TokenHash, string HarnessesJson, DateTimeOffset CreatedDate, DateTimeOffset? LastSeenDate, DateTimeOffset? RevokedDate, bool Online)
{
    public bool Revoked => RevokedDate != null;
}

/// <summary>Who a runner token authenticated as.</summary>
public sealed record AssistantRunnerIdentity(Guid RunnerId, int UserId, string Name);

/// <summary>What a run token authenticated: the run, the attempt it is for, and whose it is. Everything is the server's own record.</summary>
public sealed record AssistantRunIdentity(Guid RunId, Guid ConversationId, int Attempt, int UserId, int SpaceId, Guid RunnerId, string Harness);

/// <summary>A run a runner took: the fence (<see cref="Attempt"/>), what it is asked and for whom.</summary>
public sealed record LocalClaim(Guid RunId, Guid ConversationId, int Attempt, int UserId, int SpaceId, string Title, string Harness, string InputKind, string InputText);

/// <summary>Where a run is, for the runner that holds (or held) it: the status, and whether this attempt is the current one.</summary>
public sealed record LocalRunState(Guid RunId, int Attempt, string Status, int UserId, int SpaceId, Guid ConversationId);

/// <summary>One tool call the harness made through /mcp, as the server recorded it.</summary>
/// <param name="TextSeq">The last piece of text the runner had sent when the harness made the call: what orders the text and the calls in the stored turn.</param>
public sealed record LocalToolCall(string ToolCallId, string Name, string ArgumentsJson, string ResultText, bool IsError, string AwaitingPlanId, int TextSeq = 0);

/// <summary>What the runner reported and the harness did during one attempt: its text pieces, in order, and its tool calls, in order.</summary>
public sealed record LocalTurn(IReadOnlyList<LocalTextPiece> Pieces, IReadOnlyList<LocalToolCall> ToolCalls)
{
    public LocalTurn(string text, IReadOnlyList<LocalToolCall> toolCalls) : this(string.IsNullOrEmpty(text) ? [] : [new LocalTextPiece(1, text)], toolCalls)
    {
    }

    public string Text => string.Concat(Pieces.Select(p => p.Text));
}

/// <summary>One piece of text the runner sent, with its sequence number.</summary>
public sealed record LocalTextPiece(int Seq, string Text);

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
    public static List<AssistantRunnerHarnessDto> Clean(IEnumerable<AssistantRunnerHarnessDto> reported) => (reported ?? []).Where(h => !string.IsNullOrWhiteSpace(h?.Id)).Take(AssistantRunnerLimits.MaxHarnesses).Select(h => new AssistantRunnerHarnessDto { Id = Short(h.Id), DisplayName = Short(h.DisplayName ?? h.Id), Version = Short(h.Version), Ready = h.Ready, Problem = h.Ready ? null : Short(h.Problem), Action = h.Ready ? null : KnownAction(h.Action) }).ToList();

    private static string KnownAction(string action) => AssistantRunnerHarnessActions.All.FirstOrDefault(known => known == action);

    public static string Short(string text)
    {
        if (text == null) return null;

        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();

        return clean.Length > AssistantRunnerLimits.MaxNameLength ? clean[..AssistantRunnerLimits.MaxNameLength] : clean;
    }
}
