using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// One run, start to finish, on the worker that claimed it: heartbeat → not already cancelled → settings → owner → space allowed → messages → request parts → started → settle what it waited for → turns → finished. Each
/// step enriches <c>_ctx</c> or throws the exception of its own exit reason; <see cref="EndAsync"/> turns that into the run's last write. Every write of the run is compare-and-set on the attempt
/// (see <see cref="IAssistantRunStore"/>): a worker that lost the run learns it from a refused write and writes nothing more.
/// </summary>
public sealed partial class AssistantRunExecution(IAssistantRunStore runs, IAssistantModelDataProvider settingsProvider, IModelClientRegistry clients, IAssistantToolExecutor tools, McpToolCatalog catalog, ISpaceDataProvider spaces, ISpaceAgentPolicyService policies, IPlanApprovals approvals)
{
    private RunContext _ctx;

    public async Task RunAsync(ClaimedRun claim, CancellationToken workerToken)
    {
        _ctx = new RunContext(claim, workerToken);

        try
        {
            StartHeartbeat();
            EnsureNotCancelled();
            await LoadSettingsAsync();
            EnsureEnabled();
            await LoadOwnerAsync();
            await EnsureSpaceAllowedAsync();
            await LoadMessagesAsync();
            BuildRequestParts();
            await EmitStartedAsync();
            await ResolveAwaitedApprovalAsync();
            await RunTurnsAsync();
            await FinishAsync(new RunOutcome(AssistantRunStatus.Completed));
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
        _ctx.Limits = _ctx.Settings?.ToLimits() ?? new Squid.Message.Models.Assistant.AssistantModelLimits();
        _ctx.Duration.CancelAfter(TimeSpan.FromSeconds(_ctx.Limits.MaxRunDurationSeconds));
    }

    private void EnsureEnabled()
    {
        if (_ctx.Settings is not { Enabled: true })
            throw new AssistantRunUnavailableException("it is switched off");

        _ctx.Client = clients.Resolve(_ctx.Settings.Format);
        _ctx.Connection = new Squid.Message.Models.Assistant.ModelConnection(_ctx.Settings.Endpoint, _ctx.Settings.ApiKey, _ctx.Settings.Model, TimeSpan.FromSeconds(_ctx.Limits.MaxRunDurationSeconds));
    }

    private async Task LoadOwnerAsync() => _ctx.Owner = await runs.FindOwnerAsync(_ctx.Claim.ConversationId, _ctx.Token) ?? throw new AssistantRunUnavailableException("the conversation no longer exists");

    private async Task EnsureSpaceAllowedAsync()
    {
        var policy = await policies.GetAsync(_ctx.Owner.SpaceId, _ctx.Token);

        if (policy.AgentAccess == Squid.Message.Enums.AiAgents.AgentAccess.Disabled)
            throw new AssistantRunUnavailableException("AI agents are disabled in this space");

        _ctx.SpaceName = (await spaces.GetByIdAsync(_ctx.Owner.SpaceId, _ctx.Token))?.Name ?? _ctx.Owner.SpaceId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task LoadMessagesAsync() => _ctx.Messages = await runs.LoadMessagesAsync(_ctx.Claim.ConversationId, _ctx.Token);

    private void BuildRequestParts()
    {
        _ctx.Tools = AssistantModelTools.From(catalog.Tools);
        _ctx.SystemPrompt = AssistantSystemPrompt.For(_ctx.SpaceName);
    }
}
