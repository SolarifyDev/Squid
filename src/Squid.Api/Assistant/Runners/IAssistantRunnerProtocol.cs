using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.Api.Assistant.Runners;

/// <summary>
/// The server's side of the runner protocol, for a computer that already holds its token: the long poll that hands it work, and what it reports about a run (its text, signs of life, its end). Every call names the attempt it is for and the
/// computer it comes from: another computer's run, and an attempt that no longer holds the run, are answered <c>Lost</c> and change nothing. What a runner reports is only ever text; tool calls and approvals come from the server's own record of
/// what its harness did through <c>/mcp</c>.
/// </summary>
public interface IAssistantRunnerProtocol
{
    /// <summary>
    /// Waits up to <paramref name="waitSeconds"/> (at most <see cref="AssistantRunnerLimits.MaxWaitSeconds"/>) for a run of one of this computer's conversations and hands it over (claimed, its attempt's token made, its start written). Holds no database
    /// connection while it waits: it looks at the table, then waits for a wake on this replica or the next look. Nothing is claimed while "My computer" is switched off. Ends quietly when <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<RunnerWorkDto> GetWorkAsync(AssistantRunnerIdentity runner, int waitSeconds, string mcpUrl, CancellationToken ct);

    Task<RunnerRunStateDto> AppendTextAsync(AssistantRunnerIdentity runner, Guid runId, RunnerTextBody body, CancellationToken ct);

    Task<RunnerRunStateDto> HeartbeatAsync(AssistantRunnerIdentity runner, Guid runId, RunnerHeartbeatBody body, CancellationToken ct);

    /// <summary>Ends the attempt: a finished answer (or one that now waits for a person's approval), a stop, or a failure. Idempotent per attempt.</summary>
    Task<RunnerFinishDto> FinishAsync(AssistantRunnerIdentity runner, Guid runId, RunnerFinishBody body, CancellationToken ct);
}
