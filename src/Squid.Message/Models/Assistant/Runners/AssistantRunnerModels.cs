using Squid.Message.Attributes;

namespace Squid.Message.Models.Assistant.Runners;

/// <summary>A harness (Claude Code, Antigravity ...) a paired computer found, as the runner reports it.</summary>
public class AssistantRunnerHarnessDto : IBaseModel
{
    public string Id { get; set; }

    public string DisplayName { get; set; }

    public string Version { get; set; }

    /// <summary>Whether a conversation can start on it now.</summary>
    public bool Ready { get; set; }

    /// <summary>Why it is not ready, in a few words; null when it is.</summary>
    public string Problem { get; set; }
}

/// <summary>A paired computer as its owner sees it.</summary>
public class AssistantRunnerDto : IBaseModel
{
    public Guid Id { get; set; }

    public string Name { get; set; }

    public string Platform { get; set; }

    public string Version { get; set; }

    /// <summary>Seen within the last minute.</summary>
    public bool Online { get; set; }

    public DateTimeOffset? LastSeenDate { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public List<AssistantRunnerHarnessDto> Harnesses { get; set; } = new();
}

/// <summary>The one-time code that pairs a computer. Shown to its owner once.</summary>
public class AssistantRunnerPairingDto : IBaseModel
{
    [SecretField]
    public string Code { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
