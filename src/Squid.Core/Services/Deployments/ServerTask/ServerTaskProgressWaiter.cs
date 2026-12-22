using System.Diagnostics;
using System.Text.Json;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Settings.Mcp;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Core.Services.Deployments.ServerTask;

public interface IServerTaskProgressWaiter : IScopedDependency
{
    /// <summary>
    /// Waits, up to the request's seconds, until the task has log lines after the cursor, has finished, or changed state (or pending
    /// interruptions), then answers what it is doing now; null when no task has the id.
    /// </summary>
    Task<ServerTaskProgressUpdateDto> WaitAsync(WaitServerTaskProgressRequest request, CancellationToken ct = default);
}

/// <summary>
/// Reads the database again when somebody says that the task changed (<see cref="ILiveWatcher"/>, on any pod), and every few seconds when nobody
/// does: each read is two short no-tracking queries (the task, then its lines after the cursor), and nothing is held open while it sleeps. A
/// caller that hears progress (<see cref="ICallProgress"/>) is told the step and the last line while it waits for the end. The lines it carries are bounded by count (take) and by characters (what an MCP answer
/// holds whole), so the answer, cursor included, is never cut. The task is read before its lines, so lines written before the task finished
/// are in the answer that reports it finished.
/// </summary>
public sealed class ServerTaskProgressWaiter : IServerTaskProgressWaiter
{
    /// <summary>What an answer needs besides its lines: state, step, progress and the MCP next step, with room to spare.</summary>
    internal const int AnswerHeadroomChars = 8_000;

    internal const int MinLineBudgetChars = 2_000;

    private const int CutLineOverheadChars = 600;

    private readonly IServerTaskDataProvider _taskDataProvider;
    private readonly IServerTaskLogDataProvider _logDataProvider;
    private readonly IActivityLogDataProvider _activityLogDataProvider;
    private readonly ServerTaskProgressWaitSetting _setting;
    private readonly ILiveWatcher _watcher;
    private readonly LiveEventSetting _liveSetting;
    private readonly ICallProgress _progress;
    private readonly McpSetting _mcpSetting;
    private readonly IServerTaskStepReader _stepReader;
    private readonly IRequestProvenanceAccessor _provenance;
    private readonly IAssistantRunAccessor _assistantRun;

    /// <summary>The longest one call waits for a task to finish for the in-product assistant, whose calls run in the server and have no HTTP time limit; a longer deployment is waited for again by a second call.</summary>
    public static readonly TimeSpan MaxAssistantUntilDoneWait = TimeSpan.FromMinutes(30);

    public ServerTaskProgressWaiter(IServerTaskDataProvider taskDataProvider, IServerTaskLogDataProvider logDataProvider, IActivityLogDataProvider activityLogDataProvider, IServerTaskStepReader stepReader, ServerTaskProgressWaitSetting setting, McpSetting mcpSetting, ILiveWatcher watcher, LiveEventSetting liveSetting, ICallProgress progress, IRequestProvenanceAccessor provenance = null, IAssistantRunAccessor assistantRun = null)
    {
        _assistantRun = assistantRun;
        _provenance = provenance;
        _stepReader = stepReader;
        _mcpSetting = mcpSetting;
        _taskDataProvider = taskDataProvider;
        _logDataProvider = logDataProvider;
        _activityLogDataProvider = activityLogDataProvider;
        _setting = setting;
        _watcher = watcher;
        _liveSetting = liveSetting;
        _progress = progress;
    }

    public async Task<ServerTaskProgressUpdateDto> WaitAsync(WaitServerTaskProgressRequest request, CancellationToken ct = default)
    {
        using var watch = _watcher.Watch(LiveTopic.ServerTask(request.TaskId));

        if (request.UntilDone) return await WaitUntilDoneAsync(request, watch, ct).ConfigureAwait(false);

        var clock = Stopwatch.StartNew();
        var take = TakeOf(request);

        var baseline = await ObserveAsync(request, take, ct).ConfigureAwait(false);

        if (baseline == null) return null;

        var latest = await WaitForNewsAsync(request, baseline, watch, clock, ct).ConfigureAwait(false);

        latest = await SettleOutcomeAsync(request, latest, take, watch, ct).ConfigureAwait(false);

        if (latest == null) return null;

        return await BuildUpdateAsync(latest, request.AfterSequenceNumber, take, fromEnd: false, ct).ConfigureAwait(false);
    }

    // The wait for the end: no answer for a new line, only for a task that finished or needs a person, with the end of the log.
    private async Task<ServerTaskProgressUpdateDto> WaitUntilDoneAsync(WaitServerTaskProgressRequest request, ILiveWatch watch, CancellationToken ct)
    {
        var take = UntilDoneTakeOf(request);
        var task = await WaitForEndAsync(request, UntilDoneLimitOf(request), watch, ct).ConfigureAwait(false);

        if (task == null) return null;

        var settled = await SettleOutcomeAsync(request, new Observation(task, []), 1, watch, ct).ConfigureAwait(false);

        if (settled == null) return null;

        var tail = await _logDataProvider.GetLatestLogsByTaskAsync(request.TaskId, take, ct).ConfigureAwait(false);

        return await BuildUpdateAsync(new Observation(settled.Task, tail), request.AfterSequenceNumber, take, fromEnd: true, ct).ConfigureAwait(false);
    }

    private async Task<Persistence.Entities.Deployments.ServerTask> WaitForEndAsync(WaitServerTaskProgressRequest request, TimeSpan limit, ILiveWatch watch, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var task = await _taskDataProvider.GetServerTaskByIdNoTrackingAsync(request.TaskId, ct).ConfigureAwait(false);

        while (task != null && !IsDoneOrNeedsAPerson(task) && clock.Elapsed < limit)
        {
            await TellProgressAsync(task, ct).ConfigureAwait(false);
            await WaitForChangeAsync(watch, TimeSpan.FromMilliseconds(_setting.UntilDoneReadGapMilliseconds), limit - clock.Elapsed, ct).ConfigureAwait(false);

            task = await _taskDataProvider.GetServerTaskByIdNoTrackingAsync(request.TaskId, ct).ConfigureAwait(false);
        }

        return task;
    }

    // "Step 2: Build — Compiling…", or the task's state while no step runs. The line is what a script printed: cleaned and cut, as all text of others shown to a person is.
    private async Task TellProgressAsync(Persistence.Entities.Deployments.ServerTask task, CancellationToken ct)
    {
        if (!_progress.IsHeard) return;

        var nodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(task.Id, ct).ConfigureAwait(false);
        var last = await _logDataProvider.GetLatestLogsByTaskAsync(task.Id, 1, ct).ConfigureAwait(false);
        var now = CurrentStepOf(nodes)?.Name ?? task.State;

        await _progress.TellAsync(PersonText.Line(last.Count == 0 ? now : $"{now} — {last[0].MessageText}"), ct).ConfigureAwait(false);
    }

    // Until the task changed, or nobody said so for a while; changes that come in a burst are read together, the gap after the last read.
    private async Task WaitForChangeAsync(ILiveWatch watch, TimeSpan gap, TimeSpan left, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();

        await watch.WaitAsync(Bounded(_liveSetting.FallbackRead, left), ct).ConfigureAwait(false);

        if (clock.Elapsed < Bounded(gap, left)) await Task.Delay(Bounded(gap, left) - clock.Elapsed, ct).ConfigureAwait(false);
    }

    private static TimeSpan Bounded(TimeSpan wait, TimeSpan left) => TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(wait.TotalMilliseconds, left.TotalMilliseconds)));

    /// <summary>The end of an until-done wait: the task finished, or waits for a person (an interruption to answer, or paused).</summary>
    internal static bool IsDoneOrNeedsAPerson(Persistence.Entities.Deployments.ServerTask task) => TaskState.IsTerminal(task.State) || task.HasPendingInterruptions || string.Equals(task.State, TaskState.Paused, StringComparison.OrdinalIgnoreCase);

    // The in-product assistant's call runs in the server: it waits as long as the task needs. Anyone else, and the assistant's own call when a harness on a person's computer makes it over HTTP (its proxy and the harness cut a call off), is bound by the HTTP request that carries the call, so by the seconds asked for (at most 25).
    private TimeSpan UntilDoneLimitOf(WaitServerTaskProgressRequest request) => _provenance?.Current.Origin == CallerOrigin.Assistant && _assistantRun?.HttpBound != true ? MaxAssistantUntilDoneWait : TimeSpan.FromSeconds(WaitSecondsOf(request));

    internal static int UntilDoneTakeOf(WaitServerTaskProgressRequest request) => Math.Clamp(request.Take ?? WaitServerTaskProgressRequest.DefaultUntilDoneTake, 1, WaitServerTaskProgressRequest.MaxTake);

    internal sealed record Observation(Persistence.Entities.Deployments.ServerTask Task, List<ServerTaskLog> Lines);

    private async Task<Observation> WaitForNewsAsync(WaitServerTaskProgressRequest request, Observation baseline, ILiveWatch watch, Stopwatch clock, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(WaitSecondsOf(request));
        var latest = baseline;

        while (latest != null && !HasNews(baseline, latest) && clock.Elapsed < limit)
        {
            await WaitForChangeAsync(watch, _liveSetting.MinReadGap, limit - clock.Elapsed, ct).ConfigureAwait(false);

            latest = await ObserveAsync(request, TakeOf(request), ct).ConfigureAwait(false);
        }

        return latest;
    }

    // A run writes its definitive outcome line right after the state write, then marks its task node; a finished task whose node still runs is read
    // again (bounded) so the answer that says it finished carries that line. A node that never leaves Running (a crashed run) costs only the bound.
    private async Task<Observation> SettleOutcomeAsync(WaitServerTaskProgressRequest request, Observation latest, int take, ILiveWatch watch, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromMilliseconds(_setting.OutcomeSettleMilliseconds);

        while (latest != null && TaskState.IsTerminal(latest.Task.State) && clock.Elapsed < limit && await IsOutcomePendingAsync(latest.Task.Id, ct).ConfigureAwait(false))
        {
            await WaitForChangeAsync(watch, _liveSetting.MinReadGap, limit - clock.Elapsed, ct).ConfigureAwait(false);

            latest = await ObserveAsync(request, take, ct).ConfigureAwait(false);
        }

        return latest;
    }

    private async Task<bool> IsOutcomePendingAsync(int taskId, CancellationToken ct)
    {
        var nodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(taskId, ct).ConfigureAwait(false);

        return IsOutcomePending(nodes);
    }

    internal static bool IsOutcomePending(IReadOnlyCollection<Persistence.Entities.Deployments.ActivityLog> nodes) => nodes.FirstOrDefault(n => n.NodeType == DeploymentActivityLogNodeType.Task && n.ParentId == null)?.Status == DeploymentActivityLogNodeStatus.Running;

    // One more line than the page, so the answer knows whether more follow.
    private async Task<Observation> ObserveAsync(WaitServerTaskProgressRequest request, int take, CancellationToken ct)
    {
        var task = await _taskDataProvider.GetServerTaskByIdNoTrackingAsync(request.TaskId, ct).ConfigureAwait(false);

        if (task == null) return null;

        var lines = await _logDataProvider.GetLogsByTaskIdAfterSequenceAsync(request.TaskId, request.AfterSequenceNumber, take + 1, ct).ConfigureAwait(false);

        return new Observation(task, lines);
    }

    private async Task<ServerTaskProgressUpdateDto> BuildUpdateAsync(Observation latest, long? cursor, int take, bool fromEnd, CancellationToken ct)
    {
        var nodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(latest.Task.Id, ct).ConfigureAwait(false);
        var (steps, omitted) = StepsWithinBudget(await _stepReader.ReadAsync(latest.Task.Id, nodes, ct).ConfigureAwait(false), StepBudget());
        var page = latest.Lines.Take(take).Select(ServerTaskService.MapLog).ToList();
        var lines = fromEnd ? WithinBudgetFromEnd(page, LineBudget(SizeOf(steps))) : WithinBudget(page, LineBudget(SizeOf(steps)));

        return new ServerTaskProgressUpdateDto
        {
            TaskId = latest.Task.Id,
            State = latest.Task.State,
            IsCompleted = TaskState.IsTerminal(latest.Task.State),
            HasPendingInterruptions = latest.Task.HasPendingInterruptions,
            CurrentStep = CurrentStepOf(nodes),
            Progress = ServerTaskService.BuildProgress(latest.Task, nodes),
            Steps = steps,
            EarlierStepsOmitted = omitted,
            NewLines = lines,
            HasMoreLines = !fromEnd && (latest.Lines.Count > take || lines.Count < page.Count),
            NextSequenceNumber = NextCursor(lines, cursor)
        };
    }

    // The lines' share of an answer an MCP client is sent whole: what is left of MaxResultChars after the steps, the rest of the answer and the next step.
    private int LineBudget(int stepChars) => Math.Max(_mcpSetting.MaxResultChars - AnswerHeadroomChars - stepChars, MinLineBudgetChars);

    // The steps never take more than half of what the answer has besides its headroom, so the lines always keep the other half.
    private int StepBudget() => Math.Max((_mcpSetting.MaxResultChars - AnswerHeadroomChars) / 2, 0);

    /// <summary>
    /// The steps that fit <paramref name="budget"/> characters of JSON: the earliest are left out first (a run is followed from where it is), and
    /// how many were left out is answered with them.
    /// </summary>
    internal static (List<ServerTaskStepStatusDto> Steps, int Omitted) StepsWithinBudget(List<ServerTaskStepStatusDto> steps, int budget)
    {
        var sizes = steps.Select(s => JsonSerializer.Serialize(s).Length + 1).ToList();
        var skip = 0;

        for (var total = sizes.Sum() + 2; skip < steps.Count && total > budget; skip++) total -= sizes[skip];

        return (steps.Skip(skip).ToList(), skip);
    }

    private static int SizeOf(List<ServerTaskStepStatusDto> steps) => JsonSerializer.Serialize(steps).Length;

    /// <summary>
    /// The first lines that fit <paramref name="budget"/> characters of JSON (measured with every non-ASCII character escaped, the most it can take).
    /// A first line that alone does not fit is cut to fit and marked, so an answer always carries at least one line and its cursor always advances.
    /// </summary>
    internal static List<ServerTaskLogElementDto> WithinBudget(IReadOnlyList<ServerTaskLogElementDto> lines, int budget)
    {
        var kept = new List<ServerTaskLogElementDto>();
        var used = 0;

        foreach (var line in lines)
        {
            var size = SizeOf(line);

            if (used + size > budget) return kept.Count == 0 ? [Cut(line, budget)] : kept;

            kept.Add(line);
            used += size;
        }

        return kept;
    }

    /// <summary>The last lines that fit <paramref name="budget"/> (the end of a log is what an until-done answer is for): <see cref="WithinBudget"/> from the other end, in order again.</summary>
    internal static List<ServerTaskLogElementDto> WithinBudgetFromEnd(IReadOnlyList<ServerTaskLogElementDto> lines, int budget)
    {
        var kept = WithinBudget(lines.Reverse().ToList(), budget);

        kept.Reverse();

        return kept;
    }

    private static int SizeOf(ServerTaskLogElementDto line) => JsonSerializer.Serialize(line).Length;

    // Each text gets a share of the budget, counted as if every character were escaped (\uXXXX, six characters).
    private static ServerTaskLogElementDto Cut(ServerTaskLogElementDto line, int budget)
    {
        var keep = Math.Max((budget - CutLineOverheadChars) / 12, 1);

        return new ServerTaskLogElementDto { Id = line.Id, SequenceNumber = line.SequenceNumber, Category = line.Category, Source = line.Source, OccurredAt = line.OccurredAt, MessageText = CutText(line.MessageText, keep), Detail = CutText(line.Detail, keep) };
    }

    internal static string CutText(string text, int keep) => text == null || text.Length <= keep ? text : $"{text[..keep]}{CutMarker}{text.Length - keep} more characters]";

    internal const string CutMarker = "… [cut: ";

    // A finished task is news even with no new lines: there is nothing more to wait for.
    internal static bool HasNews(Observation baseline, Observation latest) => latest.Lines.Count > 0 || TaskState.IsTerminal(latest.Task.State) || !string.Equals(baseline.Task.State, latest.Task.State, StringComparison.OrdinalIgnoreCase) || baseline.Task.HasPendingInterruptions != latest.Task.HasPendingInterruptions;

    internal static long? NextCursor(IReadOnlyList<ServerTaskLogElementDto> lines, long? cursor) => lines.Count == 0 ? cursor : lines[^1].SequenceNumber;

    // The running step with the highest order (parallel steps run together), else the step that started last.
    internal static ServerTaskCurrentStepDto CurrentStepOf(IReadOnlyCollection<Persistence.Entities.Deployments.ActivityLog> nodes)
    {
        var steps = nodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Step).ToList();
        var step = steps.Where(s => s.Status == DeploymentActivityLogNodeStatus.Running).MaxBy(s => s.SortOrder) ?? steps.MaxBy(s => s.StartedAt);

        return step == null ? null : new ServerTaskCurrentStepDto { Name = step.Name, Index = step.SortOrder, Status = step.Status };
    }

    internal static int TakeOf(WaitServerTaskProgressRequest request) => Math.Clamp(request.Take ?? WaitServerTaskProgressRequest.DefaultTake, 1, WaitServerTaskProgressRequest.MaxTake);

    internal static int WaitSecondsOf(WaitServerTaskProgressRequest request) => Math.Clamp(request.WaitSeconds, WaitServerTaskProgressRequest.MinWaitSeconds, WaitServerTaskProgressRequest.MaxWaitSeconds);
}
