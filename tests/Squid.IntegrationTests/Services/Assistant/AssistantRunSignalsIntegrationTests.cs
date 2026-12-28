using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on real Postgres: whichever way a run gets an event, whoever follows the run is told, and only once the event can be read. A way that forgets it still works, but is shown only at the next slow read, which no
/// other test would notice.
/// </summary>
public class AssistantRunSignalsIntegrationTests : IntegrationTestBase<AssistantRunSignalsIntegrationTests>
{
    private const int Alice = 101;

    private static readonly RunEvent Event = new(AssistantEventKinds.TextDelta, "{}");

    public AssistantRunSignalsIntegrationTests() : base("AssistantRunSignals", "squid_it_assistant_run_signals")
    {
        SqlAsync("DELETE FROM assistant_conversation").GetAwaiter().GetResult();
        SqlAsync("DELETE FROM assistant_runner").GetAwaiter().GetResult();
    }

    public static TheoryData<string> Ways => new(Builtin.Keys.Concat(Local.Keys));

    private static readonly Dictionary<string, Func<AssistantRunSignalsIntegrationTests, Guid, Guid, Task>> Builtin = new()
    {
        ["an event"] = (t, _, run) => t.Runs(r => r.AppendEventsAsync(run, 1, [Event], default)),
        ["its last turn"] = (t, _, run) => t.Runs(r => r.CompleteAsync(run, 1, new RunCompletion([ModelMessage.FromAssistant("a")], new ModelUsage(1, 1), [Event]), default)),
        ["a pause"] = (t, _, run) => t.PauseAsync(run),
        ["an answered approval"] = async (t, _, run) =>
        {
            await t.PauseAsync(run, withEvent: false);
            await t.SqlAsync("UPDATE assistant_run SET status = 'Running' WHERE id = $1", run);
            await t.Runs(r => r.ResolveAwaitedAsync(run, 1, new RunResolution(ModelMessage.FromToolResult("c", "done"), [Event]), default));
        },
        ["a failure"] = (t, _, run) => t.Runs(r => r.FinishAsync(run, 1, new RunOutcome(AssistantRunStatus.Failed, AssistantRunErrorKind.Internal, "m"), default)),
        ["too many takeovers"] = async (t, _, run) =>
        {
            await t.SqlAsync("UPDATE assistant_run SET takeovers = 100, lease_until = now() - interval '1 second' WHERE id = $1", run);
            await t.Run<IAssistantRunStore>(r => r.EndExhaustedAsync(default));
        },
        ["a cancel before it started"] = async (t, conversation, run) =>
        {
            await t.SqlAsync("UPDATE assistant_run SET status = 'Queued' WHERE id = $1", run);
            await t.Conversations(s => s.CancelAsync(conversation, run, Alice, default));
        }
    };

    private static readonly Dictionary<string, Func<AssistantRunSignalsIntegrationTests, Guid, Guid, Task>> Local = new()
    {
        ["a tool call on a computer"] = (t, _, run) => t.LocalRuns(s => s.BeginToolCallAsync(run, 1, "c", "squid_get_context", "{}", Event, default)),
        ["the end of a tool call on a computer"] = async (t, _, run) =>
        {
            await t.SqlAsync("INSERT INTO assistant_run_tool_call (run_id, attempt, seq, tool_call_id, name, arguments_json, text_seq) VALUES ($1, 1, 1, 'c', 'squid_get_context', '{}', 0)", run);
            await t.LocalRuns(s => s.FinishToolCallAsync(run, 1, "c", "text", false, null, Event, default));
        },
        ["a revoked computer"] = (t, _, _) => t.Runners(s => s.RevokeAsync(t._runner, Alice, default)),
        ["a computer that went away"] = async (t, _, run) =>
        {
            await t.SqlAsync("UPDATE assistant_run SET status = 'Queued', queued_date = now() - interval '1 hour' WHERE id = $1", run);
            await t.SqlAsync("UPDATE assistant_runner SET last_seen_date = now() - interval '1 hour'");
            await t.LocalRuns(s => s.FailOfflineAsync(default));
        }
    };

    private Guid _runner;

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task WhoeverFollowsARun_IsToldOfEveryEvent_OnceItCanBeRead(string way)
    {
        var isLocal = Local.TryGetValue(way, out var write);
        var (conversation, run) = await RunningAsync(isLocal);

        await Run<ILiveWatcher>(async watcher =>
        {
            using var watch = watcher.Watch(LiveTopic.AssistantRun(run));

            var seen = Task.Run(() => FirstSeenAsync(watch, run));

            await (write ?? Builtin[way])(this, conversation, run);

            (await seen).ShouldBeGreaterThan(0, "told, and only after the event was committed");
        });
    }

    [Fact]
    public async Task AWriteThatIsRefused_TellsNobody()
    {
        var (_, run) = await RunningAsync(isLocal: false);

        await Run<ILiveWatcher>(async watcher =>
        {
            using var watch = watcher.Watch(LiveTopic.AssistantRun(run));

            (await Runs(r => r.AppendEventsAsync(run, attempt: 7, [Event], default))).ShouldBeFalse();
            (await watch.WaitAsync(TimeSpan.FromMilliseconds(200), default)).ShouldBeFalse();
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<(Guid Conversation, Guid Run)> RunningAsync(bool isLocal)
    {
        if (isLocal) _runner = await PairAsync();

        var engine = isLocal ? new AssistantEngineSelection("local", _runner, "antigravity") : AssistantEngineSelection.Builtin;
        var conversation = await Conversations(s => s.CreateAsync(Alice, 1, null, engine, default));
        var sent = await Conversations(s => s.SendAsync(conversation.Id, Alice, "hello", default));

        await SqlAsync("UPDATE assistant_run SET status = 'Running', attempt = 1, lease_until = now() + interval '1 minute', started_date = now() WHERE id = $1", sent.Run.Id);

        return (conversation.Id, sent.Run.Id);
    }

    private async Task<Guid> PairAsync()
    {
        var code = AssistantRunnerCredentials.Hash(Guid.NewGuid().ToString("N"));

        await Runners(s => s.SavePairingAsync(Alice, code, default));

        return (await Runners(s => s.RedeemPairingAsync(code, Guid.NewGuid(), "computer", "darwin-arm64", "0.1.0", AssistantRunnerCredentials.Hash(AssistantRunnerCredentials.NewRunnerToken()), default))).Id;
    }

    private Task PauseAsync(Guid run, bool withEvent = true) => Runs(r => r.PauseAsync(run, 1, new RunPause([ModelMessage.FromAssistant("a", [new ModelToolCall("c", "squid_apply_plan", "{}")]), ModelMessage.FromToolResult("c", "waiting")], new ModelUsage(1, 1), new AwaitingApproval("plan", "c", "{}", DateTimeOffset.UtcNow.AddMinutes(5)), withEvent ? [Event] : []), default));

    // Read only when told: an event told of before its commit is never seen, because nothing tells of it again.
    private async Task<long> FirstSeenAsync(ILiveWatch watch, Guid run)
    {
        while (await watch.WaitAsync(TimeSpan.FromSeconds(10), default))
        {
            var events = await EventsAsync(run);

            if (events > 0) return events;
        }

        return -1;
    }

    private Task<long> EventsAsync(Guid run) => Run<AssistantDb, long>(async db => (await db.QueryAsync("SELECT count(*) FROM assistant_event WHERE run_id = $1", [run], r => r.GetInt64(0), default)).Single());

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task<T> Conversations<T>(Func<IAssistantConversationStore, Task<T>> action) => Run<IAssistantConversationStore, T>(action);

    private Task<T> Runs<T>(Func<IAssistantRunStore, Task<T>> action) => Run<IAssistantRunStore, T>(action);

    private Task<T> LocalRuns<T>(Func<IAssistantLocalRunStore, Task<T>> action) => Run<IAssistantLocalRunStore, T>(action);

    private Task<T> Runners<T>(Func<IAssistantRunnerStore, Task<T>> action) => Run<IAssistantRunnerStore, T>(action);
}
