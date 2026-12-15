using System.Diagnostics;
using System.Text.Json;
using Squid.Core.Settings.Mcp;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Settings.ServerTask;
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
/// Polls the database, so a wait on any pod sees writes from every pod: each poll is two short no-tracking queries (the task, then its lines
/// after the cursor), and nothing is held open while it sleeps. The lines it carries are bounded by count (take) and by characters (what an MCP answer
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
    private readonly McpSetting _mcpSetting;
    private readonly IServerTaskStepReader _stepReader;
    private readonly IRunbookTaskAccessGuard _runbookTaskAccessGuard;

    public ServerTaskProgressWaiter(IServerTaskDataProvider taskDataProvider, IServerTaskLogDataProvider logDataProvider, IActivityLogDataProvider activityLogDataProvider, IServerTaskStepReader stepReader, ServerTaskProgressWaitSetting setting, McpSetting mcpSetting, IRunbookTaskAccessGuard runbookTaskAccessGuard = null)
    {
        _stepReader = stepReader;
        _mcpSetting = mcpSetting;
        _taskDataProvider = taskDataProvider;
        _logDataProvider = logDataProvider;
        _activityLogDataProvider = activityLogDataProvider;
        _setting = setting;
        _runbookTaskAccessGuard = runbookTaskAccessGuard;
    }

    public async Task<ServerTaskProgressUpdateDto> WaitAsync(WaitServerTaskProgressRequest request, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var take = TakeOf(request);

        var baseline = await ObserveAsync(request, take, checkAccess: true, ct).ConfigureAwait(false);

        if (baseline == null) return null;

        var latest = await WaitForNewsAsync(request, baseline, take, clock, ct).ConfigureAwait(false);

        latest = await SettleOutcomeAsync(request, latest, take, ct).ConfigureAwait(false);

        if (latest == null) return null;

        return await BuildUpdateAsync(latest, request.AfterSequenceNumber, take, ct).ConfigureAwait(false);
    }

    internal sealed record Observation(Persistence.Entities.Deployments.ServerTask Task, List<ServerTaskLog> Lines);

    private async Task<Observation> WaitForNewsAsync(WaitServerTaskProgressRequest request, Observation baseline, int take, Stopwatch clock, CancellationToken ct)
    {
        var limit = TimeSpan.FromSeconds(WaitSecondsOf(request));
        var latest = baseline;

        while (latest != null && !HasNews(baseline, latest) && clock.Elapsed < limit)
        {
            await Task.Delay(NextSleep(clock.Elapsed, limit), ct).ConfigureAwait(false);

            latest = await ObserveAsync(request, take, checkAccess: false, ct).ConfigureAwait(false);
        }

        return latest;
    }

    // A run writes its definitive outcome line right after the state write, then marks its task node; a finished task whose node still runs is read
    // again (bounded) so the answer that says it finished carries that line. A node that never leaves Running (a crashed run) costs only the bound.
    private async Task<Observation> SettleOutcomeAsync(WaitServerTaskProgressRequest request, Observation latest, int take, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var limit = TimeSpan.FromMilliseconds(_setting.OutcomeSettleMilliseconds);

        while (latest != null && TaskState.IsTerminal(latest.Task.State) && clock.Elapsed < limit && await IsOutcomePendingAsync(latest.Task.Id, ct).ConfigureAwait(false))
        {
            await Task.Delay(NextSleep(clock.Elapsed, limit), ct).ConfigureAwait(false);

            latest = await ObserveAsync(request, take, checkAccess: false, ct).ConfigureAwait(false);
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
    private async Task<Observation> ObserveAsync(WaitServerTaskProgressRequest request, int take, bool checkAccess, CancellationToken ct)
    {
        var task = await _taskDataProvider.GetServerTaskByIdNoTrackingAsync(request.TaskId, ct).ConfigureAwait(false);

        if (task == null) return null;

        if (checkAccess && _runbookTaskAccessGuard != null)
            await _runbookTaskAccessGuard.EnsureCanViewAsync(task, ct).ConfigureAwait(false);

        var lines = await _logDataProvider.GetLogsByTaskIdAfterSequenceAsync(request.TaskId, request.AfterSequenceNumber, take + 1, ct).ConfigureAwait(false);

        return new Observation(task, lines);
    }

    private async Task<ServerTaskProgressUpdateDto> BuildUpdateAsync(Observation latest, long? cursor, int take, CancellationToken ct)
    {
        var nodes = await _activityLogDataProvider.GetTreeByTaskIdAsync(latest.Task.Id, ct).ConfigureAwait(false);
        var (steps, omitted) = StepsWithinBudget(await _stepReader.ReadAsync(latest.Task.Id, nodes, ct).ConfigureAwait(false), StepBudget());
        var page = latest.Lines.Take(take).Select(ServerTaskService.MapLog).ToList();
        var lines = WithinBudget(page, LineBudget(SizeOf(steps)));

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
            HasMoreLines = latest.Lines.Count > take || lines.Count < page.Count,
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

    private TimeSpan NextSleep(TimeSpan elapsed, TimeSpan limit) => TimeSpan.FromMilliseconds(Math.Max(1, Math.Min(_setting.PollIntervalMilliseconds, (limit - elapsed).TotalMilliseconds)));
}
