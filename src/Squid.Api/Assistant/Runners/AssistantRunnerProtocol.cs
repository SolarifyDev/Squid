using System.Text;
using Squid.Api.Assistant.Runs;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Protocol = Squid.Message.Models.Assistant.Runners.AssistantRunnerProtocol;

namespace Squid.Api.Assistant.Runners;

/// <inheritdoc cref="IAssistantRunnerProtocol"/>
public sealed partial class AssistantRunnerProtocolService(IAssistantLocalRunStore localRuns, IAssistantRunStore runs, IAssistantRunnerWake wake, IAssistantRunGate gate, IAssistantModelStatusReader status, ISpaceDataProvider spaces, Squid.Core.Services.Plans.Approvals.IPlanApprovals approvals) : IAssistantRunnerProtocol
{
    // ── Work ────────────────────────────────────────────────────────────────

    public async Task<RunnerWorkDto> GetWorkAsync(AssistantRunnerIdentity runner, int waitSeconds, string mcpUrl, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(Math.Clamp(waitSeconds, 0, AssistantRunnerLimits.MaxWaitSeconds));
        var allowed = (await status.GetAsync(ct).ConfigureAwait(false)).AllowLocalEngines;

        try
        {
            while (true)
            {
                if (allowed && await TryHandOverAsync(runner, mcpUrl, ct).ConfigureAwait(false) is { } run) return new RunnerWorkDto { Run = run };

                var left = until - DateTime.UtcNow;

                if (left <= TimeSpan.Zero) return new RunnerWorkDto();

                await wake.WaitAsync(runner.RunnerId, left < AssistantRunnerLimits.WorkPoll ? left : AssistantRunnerLimits.WorkPoll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new RunnerWorkDto();
        }
    }

    // One look at the table: claim → still allowed → start written → what the runner needs. A run that may no longer work is ended here, and the look goes on.
    private async Task<RunnerRunDto> TryHandOverAsync(AssistantRunnerIdentity runner, string mcpUrl, CancellationToken ct)
    {
        var token = AssistantRunnerCredentials.NewRunToken();
        var claim = await localRuns.ClaimAsync(runner.RunnerId, AssistantRunnerCredentials.Hash(token), ct).ConfigureAwait(false);

        if (claim == null) return null;

        var owner = OwnerOf(claim, runner);

        if (!await EnsureAllowedOrEndAsync(claim, owner, ct).ConfigureAwait(false)) return null;

        if (!await runs.AppendEventsAsync(claim.RunId, claim.Attempt, [StartedEvent(claim.Attempt)], ct).ConfigureAwait(false)) return null;

        return await BuildRunAsync(claim, token, mcpUrl, ct).ConfigureAwait(false);
    }

    private static RunOwner OwnerOf(LocalClaim claim, AssistantRunnerIdentity runner) => new(claim.UserId, claim.SpaceId, claim.Title) { Engine = AssistantEngineKinds.Local, RunnerId = runner.RunnerId, Harness = claim.Harness };

    private async Task<bool> EnsureAllowedOrEndAsync(LocalClaim claim, RunOwner owner, CancellationToken ct)
    {
        try
        {
            await gate.EnsureLocalAllowedAsync(owner, ct).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex) when (ex is AssistantRunUnavailableException or AssistantRunRunnerRevokedException)
        {
            var failure = AssistantRunErrors.Of(ex);

            await runs.FinishAsync(claim.RunId, claim.Attempt, new RunOutcome(AssistantRunStatus.Failed, failure.Kind, failure.Message), ct).ConfigureAwait(false);

            return false;
        }
    }

    private static RunEvent StartedEvent(int attempt) => new(attempt > 1 ? AssistantEventKinds.RunResumed : AssistantEventKinds.RunStarted, System.Text.Json.JsonSerializer.Serialize(new { attempt }));

    private async Task<RunnerRunDto> BuildRunAsync(LocalClaim claim, string token, string mcpUrl, CancellationToken ct)
    {
        var space = await spaces.GetByIdAsync(claim.SpaceId, ct).ConfigureAwait(false);
        var messages = await runs.LoadMessagesAsync(claim.ConversationId, ct).ConfigureAwait(false);
        var spaceName = space?.Name ?? claim.SpaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (input, history) = InputAndHistoryOf(claim, messages);

        return new RunnerRunDto { Id = claim.RunId, Attempt = claim.Attempt, ConversationId = claim.ConversationId, Harness = claim.Harness, Space = new RunnerSpaceDto { Id = claim.SpaceId, Name = spaceName }, RunToken = token, McpUrl = mcpUrl, LeaseSeconds = AssistantRunnerLimits.LeaseSeconds, SystemPrompt = AssistantSystemPrompt.For(spaceName), Input = input, History = history };
    }

    /// <summary>
    /// What the run is asked, and what came before it. An approval's outcome is the server's own text; otherwise it is what the person wrote last (the run was made for that message). The history is the person's and the assistant's words before it, oldest
    /// dropped first to stay within <see cref="AssistantRunnerLimits.MaxHistoryBytes"/>: for a harness that has no session of this conversation any more.
    /// </summary>
    public static (RunnerInputDto Input, List<RunnerHistoryItemDto> History) InputAndHistoryOf(LocalClaim claim, IReadOnlyList<ModelMessage> messages)
    {
        if (claim.InputKind == Protocol.InputApproval) return (new RunnerInputDto { Kind = Protocol.InputApproval, Text = claim.InputText }, HistoryOf(messages));

        var last = messages.ToList().FindLastIndex(m => m.Role == ModelRole.User);

        return (new RunnerInputDto { Kind = Protocol.InputMessage, Text = last < 0 ? string.Empty : messages[last].Text }, HistoryOf(messages.Take(Math.Max(last, 0)).ToList()));
    }

    private static List<RunnerHistoryItemDto> HistoryOf(IReadOnlyList<ModelMessage> messages)
    {
        var kept = new List<RunnerHistoryItemDto>();
        var bytes = 0;

        foreach (var message in messages.Where(m => m.Role is ModelRole.User or ModelRole.Assistant && !string.IsNullOrEmpty(m.Text)).Reverse())
        {
            bytes += Encoding.UTF8.GetByteCount(message.Text);

            if (bytes > AssistantRunnerLimits.MaxHistoryBytes) break;

            kept.Add(new RunnerHistoryItemDto { Role = message.Role == ModelRole.User ? "user" : "assistant", Text = message.Text });
        }

        kept.Reverse();

        return kept;
    }

    // ── What a run reports ──────────────────────────────────────────────────

    public async Task<RunnerRunStateDto> AppendTextAsync(AssistantRunnerIdentity runner, Guid runId, RunnerTextBody body, CancellationToken ct)
    {
        EnsureTextAllowed(body);

        var appended = await localRuns.AppendTextAsync(runId, runner.RunnerId, body.Attempt, body.Seq, body.Text ?? string.Empty, ct).ConfigureAwait(false);

        return StateOf(appended.Status, appended.AwaitingApproval);
    }

    public async Task<RunnerRunStateDto> HeartbeatAsync(AssistantRunnerIdentity runner, Guid runId, RunnerHeartbeatBody body, CancellationToken ct) => StateOf(await localRuns.HeartbeatAsync(runId, runner.RunnerId, body.Attempt, ct).ConfigureAwait(false));

    private static void EnsureTextAllowed(RunnerTextBody body)
    {
        if (body.Seq < 1)
            throw new FluentValidation.ValidationException("seq counts from 1");

        if (Encoding.UTF8.GetByteCount(body.Text ?? string.Empty) > AssistantRunnerLimits.MaxTextBytesPerCall)
            throw new RunnerTextTooLongException($"one call carries at most {AssistantRunnerLimits.MaxTextBytesPerCall} bytes");
    }

    private static RunnerRunStateDto StateOf(RunPulse pulse) => StateOf(pulse?.Status, pulse?.AwaitingApproval ?? false);

    private static RunnerRunStateDto StateOf(string status, bool awaitingApproval) => new() { AwaitingApproval = awaitingApproval, Status = status switch { nameof(AssistantRunStatus.Running) => Protocol.StateRunning, nameof(AssistantRunStatus.Cancelling) => Protocol.StateCancelling, _ => Protocol.StateLost } };
}
