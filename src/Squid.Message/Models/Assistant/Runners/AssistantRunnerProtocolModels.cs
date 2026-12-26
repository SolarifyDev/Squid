using Squid.Message.Attributes;

namespace Squid.Message.Models.Assistant.Runners;

/// <summary>The runner protocol's fixed words. They are on the wire between the server and the runner: never change one.</summary>
public static class AssistantRunnerProtocol
{
    public const int Version = 1;

    public const int MinVersion = 1;

    public const string RunnerTokenHeader = "X-Squid-Runner-Token";

    public const string RunTokenHeader = "X-Squid-Run-Token";

    /// <summary>Sent as <c>1</c> with the run token by a runner that passes on what comes before the answer of a tool call. An older one hands the harness the first message as the answer, so without it nothing may come first.</summary>
    public const string RelaysProgressHeader = "X-Squid-Relays-Progress";

    public const string RunnerTokenPrefix = "sqr_";

    public const string RunTokenPrefix = "sqt_";

    public const string InputMessage = "message";

    public const string InputApproval = "approval";

    public const string OutcomeCompleted = "completed";

    public const string OutcomeCancelled = "cancelled";

    public const string OutcomeFailed = "failed";

    public const string StateRunning = "Running";

    public const string StateCancelling = "Cancelling";

    public const string StateLost = "Lost";
}

public class PairAssistantRunnerBody : IBaseModel
{
    [SecretField]
    public string Code { get; set; }

    public string Name { get; set; }

    public string Platform { get; set; }

    public string Version { get; set; }
}

public class AssistantRunnerPairedDto : IBaseModel
{
    public Guid Id { get; set; }

    [SecretField]
    public string Token { get; set; }
}

public class RunnerPresenceBody : IBaseModel
{
    public string Name { get; set; }

    public string Platform { get; set; }

    public string Version { get; set; }

    public List<AssistantRunnerHarnessDto> Harnesses { get; set; } = new();
}

public class RunnerPresenceDto : IBaseModel
{
    public Guid Id { get; set; }

    /// <summary>The display name of the person the computer works for.</summary>
    public string Owner { get; set; }

    public int Protocol { get; set; } = AssistantRunnerProtocol.Version;

    public int MinProtocol { get; set; } = AssistantRunnerProtocol.MinVersion;
}

public class RunnerWorkDto : IBaseModel
{
    public RunnerRunDto Run { get; set; }
}

public class RunnerSpaceDto : IBaseModel
{
    public int Id { get; set; }

    public string Name { get; set; }
}

public class RunnerInputDto : IBaseModel
{
    public string Kind { get; set; }

    [NotLogged]
    public string Text { get; set; }
}

public class RunnerHistoryItemDto : IBaseModel
{
    public string Role { get; set; }

    [NotLogged]
    public string Text { get; set; }
}

/// <summary>A run handed to a runner: what to answer, where, and the credential that lets its harness call Squid for this attempt only.</summary>
public class RunnerRunDto : IBaseModel
{
    public Guid Id { get; set; }

    public int Attempt { get; set; }

    public Guid ConversationId { get; set; }

    public string Harness { get; set; }

    public RunnerSpaceDto Space { get; set; }

    [SecretField]
    public string RunToken { get; set; }

    public string McpUrl { get; set; }

    public int LeaseSeconds { get; set; }

    [NotLogged]
    public string SystemPrompt { get; set; }

    public RunnerInputDto Input { get; set; }

    [NotLogged]
    public List<RunnerHistoryItemDto> History { get; set; } = new();
}

public class RunnerTextBody : IBaseModel
{
    public int Attempt { get; set; }

    public int Seq { get; set; }

    [NotLogged]
    public string Text { get; set; }
}

public class RunnerHeartbeatBody : IBaseModel
{
    public int Attempt { get; set; }
}

/// <summary>
/// <see cref="Status"/> is Running, Cancelling or Lost (<see cref="AssistantRunnerProtocol"/>). <see cref="AwaitingApproval"/> is true while the current attempt has an apply that waits for a person: the answer to
/// a runner that tells it the turn can end now (finishing it completed pauses the run and shows the person the approval). An older runner ignores it.
/// </summary>
public class RunnerRunStateDto : IBaseModel
{
    public string Status { get; set; }

    public bool AwaitingApproval { get; set; }
}

public class RunnerErrorDto : IBaseModel
{
    public string Kind { get; set; }

    [NotLogged]
    public string Message { get; set; }
}

public class RunnerUsageDto : IBaseModel
{
    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }
}

public class RunnerFinishBody : IBaseModel
{
    public int Attempt { get; set; }

    public string Outcome { get; set; }

    public RunnerErrorDto Error { get; set; }

    public RunnerUsageDto Usage { get; set; }

    public string HarnessVersion { get; set; }

    public string Model { get; set; }
}

/// <summary><see cref="Status"/> is the run's: Completed, Failed, Cancelled, AwaitingApproval, or Lost.</summary>
public class RunnerFinishDto : IBaseModel
{
    public string Status { get; set; }
}
