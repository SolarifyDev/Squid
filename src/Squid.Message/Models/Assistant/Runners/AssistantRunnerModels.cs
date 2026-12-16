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

    /// <summary>What the person has to do on the computer to make it ready, one of <see cref="AssistantRunnerHarnessActions"/>; null when it is ready or no such step helps.</summary>
    public string Action { get; set; }
}

/// <summary>The steps a runner can ask of the person for a harness. A client shows the matching command; a value that is not one of these is dropped, so a runner cannot put words of its own into that command.</summary>
public static class AssistantRunnerHarnessActions
{
    public const string SignIn = "sign-in";

    public const string Check = "check";

    public const string InstallAdapter = "install-adapter";

    public static IReadOnlyList<string> All { get; } = [SignIn, Check, InstallAdapter];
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
