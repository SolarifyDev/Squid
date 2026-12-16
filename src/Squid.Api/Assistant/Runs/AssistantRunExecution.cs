using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// One run, start to finish, on the worker that claimed it: heartbeat → not already cancelled → settings → owner → still allowed → messages → request parts → started → settle what it waited for → not already answered → turns (the last turn finishes the run in the same write). Each
/// step enriches <c>_ctx</c> or throws the exception of its own exit reason; <see cref="EndAsync"/> turns that into the run's last write. Every write of the run is compare-and-set on the attempt
/// (see <see cref="IAssistantRunStore"/>): a worker that lost the run learns it from a refused write and writes nothing more.
/// </summary>
public sealed partial class AssistantRunExecution(IAssistantRunStore runs, IAssistantModelDataProvider settingsProvider, IModelClientRegistry clients, IAssistantToolExecutor tools, McpToolCatalog catalog, ISpaceDataProvider spaces, IAssistantRunGate gate, IPlanApprovals approvals, IAssistantRetryPacing pacing, IAssistantRunnerWake runnerWake)
{
    private RunContext _ctx;

    public async Task RunAsync(ClaimedRun claim, CancellationToken workerToken)
    {
        _ctx = new RunContext(claim, workerToken);

        try
        {
            StartHeartbeat();
            EnsureNotCancelled();
            await (claim.Local ? SettleForRunnerAsync() : AnswerWithModelAsync());
        }
        catch (Exception ex)
        {
            await EndAsync(ex);
        }
        finally
        {
            await StopHeartbeatAsync();
            _ctx.Dispose();
        }
    }

    // The run is the server's to answer: its own model, turn after turn, until it answers without a tool.
    private async Task AnswerWithModelAsync()
    {
        await LoadSettingsAsync();
        EnsureEnabled();
        await LoadOwnerAsync();
        await EnsureStillAllowedAsync();
        ArmRunDuration();
        await LoadSpaceNameAsync();
        await LoadMessagesAsync();
        BuildRequestParts();
        await EmitStartedAsync();
        await ResolveAwaitedApprovalAsync();
        EnsureNotAlreadyAnswered();
        await RunTurnsAsync();
    }

    // ── Preparation ─────────────────────────────────────────────────────────

    private void EnsureNotCancelled()
    {
        if (_ctx.Claim.Status != AssistantRunStatus.Cancelling) return;

        _ctx.Cancelling = true;

        throw new AssistantRunCancelledException();
    }

    private async Task LoadSettingsAsync()
    {
        _ctx.Settings = await settingsProvider.GetAsync(_ctx.Token);
    }

    private void EnsureEnabled()
    {
        if (_ctx.Settings is not { Enabled: true })
            throw new AssistantRunUnavailableException("it is switched off");

        _ctx.Client = clients.Resolve(_ctx.Settings.Format);
        _ctx.Connection = new Squid.Message.Models.Assistant.ModelConnection(_ctx.Settings.Endpoint, _ctx.Settings.ApiKey, _ctx.Settings.Model, null).WithOptions(_ctx.Settings.ToOptions());
    }

    private async Task LoadOwnerAsync() => _ctx.Owner = await runs.FindOwnerAsync(_ctx.Claim.ConversationId, _ctx.Token) ?? throw new AssistantRunUnavailableException("the conversation no longer exists");

    // Before the run starts and again before every model call: a run can outlive the reasons it was allowed. The limits are read again each time, so a change to them reaches a run in flight.
    private async Task EnsureStillAllowedAsync() => _ctx.Limits = await gate.EnsureAllowedAsync(_ctx.Owner, _ctx.Token);

    // The only clock a run has, and only when the settings set one: it starts when the run is allowed to start, and is not re-armed by later changes to the setting.
    private void ArmRunDuration()
    {
        _ctx.ArmedRunDuration = _ctx.Limits.MaxRunDuration;

        if (_ctx.ArmedRunDuration is { } maxRun) _ctx.Duration.CancelAfter(maxRun);
    }

    private async Task LoadSpaceNameAsync()
    {
        _ctx.SpaceName = (await spaces.GetByIdAsync(_ctx.Owner.SpaceId, _ctx.Token))?.Name ?? _ctx.Owner.SpaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task LoadMessagesAsync() => _ctx.Messages = await runs.LoadMessagesAsync(_ctx.Claim.ConversationId, _ctx.Token);

    private void BuildRequestParts()
    {
        _ctx.Tools = AssistantModelTools.From(catalog.Tools);
        _ctx.SystemPrompt = AssistantSystemPrompt.For(_ctx.SpaceName);
        _ctx.FixedTokens = AssistantConversationTrimmer.EstimateTokens(_ctx.SystemPrompt) + _ctx.Tools.Sum(t => AssistantConversationTrimmer.EstimateTokens(t.Name) + AssistantConversationTrimmer.EstimateTokens(t.Description) + AssistantConversationTrimmer.EstimateTokens(t.InputSchemaJson));
    }
}
