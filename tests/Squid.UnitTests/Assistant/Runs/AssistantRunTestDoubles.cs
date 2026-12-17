using System.Linq;
using System.Runtime.CompilerServices;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Identity;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Services.Assistant.Settings;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>An in-memory run store with the real store's fence: a write names an attempt, and only the attempt that holds the run writes anything.</summary>
internal sealed class InMemoryRunStore : IAssistantRunStore
{
    private readonly object _lock = new();

    public int HeldAttempt { get; set; } = 1;

    public bool Ended { get; private set; }

    public RunOwner Owner { get; set; } = new(42, 7, "t");

    public List<ModelMessage> Messages { get; } = [];

    public List<RunEvent> Events { get; } = [];

    public RunPause Paused { get; private set; }

    public RunResolution Resolved { get; private set; }

    public int Turns { get; private set; }

    public RunOutcome Outcome { get; private set; }

    public ModelUsage Usage { get; private set; } = new(0, 0);

    public AssistantRunStatus? Renewal { get; set; } = AssistantRunStatus.Running;

    public Action<int> BeforeEventWrite { get; set; }

    public Action BeforeTurnWrite { get; set; }

    public Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, CancellationToken ct) => Task.FromResult<ClaimedRun>(null);

    public Task<ClaimedRun> TryClaimAsync(string owner, TimeSpan lease, bool includeBuiltin, CancellationToken ct) => Task.FromResult<ClaimedRun>(null);

    public Task EndExhaustedAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<AssistantRunStatus?> RenewLeaseAsync(Guid runId, int attempt, TimeSpan lease, CancellationToken ct) => Task.FromResult(attempt == HeldAttempt ? Renewal : null);

    public List<int> Released { get; } = [];

    public Task<bool> ReleaseLeaseAsync(Guid runId, int attempt, CancellationToken ct)
    {
        Released.Add(attempt);

        return Task.FromResult(attempt == HeldAttempt && !Ended);
    }

    public Task<RunOwner> FindOwnerAsync(Guid conversationId, CancellationToken ct) => Task.FromResult(Owner);

    public Task<List<ModelMessage>> LoadMessagesAsync(Guid conversationId, CancellationToken ct) => Task.FromResult(Messages.ToList());

    public Task<bool> AppendTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, CancellationToken ct)
    {
        BeforeTurnWrite?.Invoke();

        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Messages.AddRange(messages);
            Turns++;
            Usage = new ModelUsage(Usage.InputTokens + usage.InputTokens, Usage.OutputTokens + usage.OutputTokens);

            return Task.FromResult(true);
        }
    }

    public Task<bool> CompleteWithTurnAsync(Guid runId, int attempt, IReadOnlyList<ModelMessage> messages, ModelUsage usage, IReadOnlyList<RunEvent> events, CancellationToken ct) => CompleteAsync(runId, attempt, new RunCompletion(messages, usage, events), ct);

    public Task<bool> CompleteAsync(Guid runId, int attempt, RunCompletion completion, CancellationToken ct)
    {
        BeforeTurnWrite?.Invoke();

        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Messages.AddRange(completion.Messages);
            Events.AddRange(completion.Events);
            Turns++;
            Usage = new ModelUsage(Usage.InputTokens + completion.Usage.InputTokens, Usage.OutputTokens + completion.Usage.OutputTokens);
            Ended = true;
            Outcome = new RunOutcome(AssistantRunStatus.Completed);
            CompletedWithTurn++;

            return Task.FromResult(true);
        }
    }

    /// <summary>How many runs ended through the one write that saves the last turn and finishes the run.</summary>
    public int CompletedWithTurn { get; private set; }

    public Task<bool> AppendEventsAsync(Guid runId, int attempt, IReadOnlyList<RunEvent> events, CancellationToken ct)
    {
        BeforeEventWrite?.Invoke(Events.Count);

        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Events.AddRange(events);

            return Task.FromResult(true);
        }
    }

    public Task<bool> PauseAsync(Guid runId, int attempt, RunPause pause, CancellationToken ct)
    {
        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Paused = pause;
            Messages.AddRange(pause.Messages);
            Events.AddRange(pause.Events);
            Turns++;
            Usage = new ModelUsage(Usage.InputTokens + pause.Usage.InputTokens, Usage.OutputTokens + pause.Usage.OutputTokens);

            return Task.FromResult(true);
        }
    }

    public Task<bool> ResolveAwaitedAsync(Guid runId, int attempt, RunResolution resolution, CancellationToken ct)
    {
        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Resolved = resolution;

            var index = Messages.FindLastIndex(m => m.Role == ModelRole.ToolResult && m.ToolCallId == resolution.Replacement.ToolCallId);

            Messages[index] = resolution.Replacement;
            Events.AddRange(resolution.Events);

            return Task.FromResult(true);
        }
    }

    public Task<bool> FinishAsync(Guid runId, int attempt, RunOutcome outcome, CancellationToken ct)
    {
        lock (_lock)
        {
            if (attempt != HeldAttempt || Ended) return Task.FromResult(false);

            Ended = true;
            Outcome = outcome;

            return Task.FromResult(true);
        }
    }

    public List<string> Kinds => Events.Select(e => e.Kind).ToList();
}

internal sealed class ScriptedToolExecutor(Func<AssistantToolCall, AssistantToolResult> answer) : IAssistantToolExecutor
{
    public List<AssistantToolCall> Calls { get; } = [];

    /// <summary>Something that happens while a tool runs (a setting changes, a person is removed): the way a test changes the world in the middle of a run.</summary>
    public Action OnCall { get; set; }

    public Task<AssistantToolResult> ExecuteAsync(AssistantToolCall call, CancellationToken ct)
    {
        Calls.Add(call);
        OnCall?.Invoke();

        return Task.FromResult(answer(call));
    }
}

/// <summary>A model that answers turn after turn from a script; every request it was sent is kept.</summary>
internal sealed class ScriptedModel(Func<int, ModelRequest, IEnumerable<ModelStreamEvent>> turn) : IModelClient
{
    public const string Name = "scripted";

    public List<ModelRequest> Requests { get; } = [];

    public List<ModelConnection> Connections { get; } = [];

    public string Kind => Name;

    public AssistantModelFormatDescriptor Describe() => new() { Kind = Name, DisplayName = Name };

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        Connections.Add(connection);
        Requests.Add(request with { Messages = request.Messages.ToList() });

        foreach (var ev in turn(Requests.Count, request))
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            yield return ev;
        }
    }

    public static IEnumerable<ModelStreamEvent> Text(string text, ModelStopReason stop = ModelStopReason.EndTurn)
    {
        yield return new ModelTextDelta(text);
        yield return new ModelFinished(ModelMessage.FromAssistant(text), stop, new ModelUsage(10, 5));
    }

    public static IEnumerable<ModelStreamEvent> ToolCalls(string text, params ModelToolCall[] calls)
    {
        if (text != null) yield return new ModelTextDelta(text);

        foreach (var call in calls) yield return new ModelToolCallCompleted(call);

        yield return new ModelFinished(ModelMessage.FromAssistant(text, calls), ModelStopReason.ToolUse, new ModelUsage(10, 5));
    }
}

/// <summary>A status reader over the fake settings row (never the key), whose limits a test may replace.</summary>
internal sealed class FakeStatusReader(FakeAssistantModelDataProvider settings) : IAssistantModelStatusReader
{
    public AssistantRunLimits LimitsOverride { get; set; }

    public bool? AllowLocalEnginesOverride { get; set; }

    public int Reads { get; private set; }

    public Task<AssistantModelStatus> GetAsync(CancellationToken ct)
    {
        Reads++;

        var row = settings.Row;

        if (row == null) return Task.FromResult(AllowLocalEnginesOverride == null ? AssistantModelStatus.Off : AssistantModelStatus.Off with { AllowLocalEngines = AllowLocalEnginesOverride.Value });

        return Task.FromResult(new AssistantModelStatus(row.Enabled, LimitsOverride ?? AssistantModelOptionCatalog.Resolve(AssistantModelOptionsJson.Parse(row.Options)), true, AllowLocalEnginesOverride ?? true));
    }
}

/// <summary>The real run gate over a fake status reader and mocks of the person, the membership and the space's policy, all answering "still allowed" until a test says otherwise.</summary>
internal sealed class RunGateKit
{
    public RunGateKit(FakeAssistantModelDataProvider settings)
    {
        Status = new FakeStatusReader(settings);
        Principals.Setup(p => p.BuildAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new System.Security.Claims.ClaimsPrincipal());
        Membership.Setup(m => m.IsMemberAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Policies.Setup(p => p.GetAsync(It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SpaceAgentPolicyDto { AgentAccess = AgentAccess.Enabled });
        Runners.Setup(r => r.FindAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync((Guid id, CancellationToken _) => new Squid.Core.Services.Assistant.Runners.AssistantRunnerRecord(id, 42, "n", "p", "v", "h", "[]", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, true));
        Gate = new AssistantRunGate(Status, Principals.Object, Membership.Object, Policies.Object, Runners.Object);
    }

    public FakeStatusReader Status { get; }

    public Mock<IAssistantPrincipalFactory> Principals { get; } = new();

    public Mock<ISpaceMembershipResolver> Membership { get; } = new();

    public Mock<ISpaceAgentPolicyService> Policies { get; } = new();

    public Mock<Squid.Core.Services.Assistant.Runners.IAssistantRunnerStore> Runners { get; } = new();

    public AssistantRunGate Gate { get; }
}

/// <summary>Retry waits that take no time: each wait is recorded, and a test can make one block until the run is cancelled.</summary>
internal sealed class ImmediateRetryPacing : IAssistantRetryPacing
{
    public List<TimeSpan> Waits { get; } = [];

    public double Jitter() => 0;

    /// <summary>Something that happens during the wait before a retry (a person cancels the run): the way a test changes the world in the middle of a backoff.</summary>
    public Func<CancellationToken, Task> DuringWait { get; set; }

    public async Task DelayAsync(TimeSpan wait, CancellationToken ct)
    {
        Waits.Add(wait);

        if (DuringWait != null) await DuringWait(ct);

        ct.ThrowIfCancellationRequested();
    }
}
