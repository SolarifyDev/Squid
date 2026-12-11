using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;
using ActivityNode = Squid.Core.Persistence.Entities.Deployments.ActivityLog;

namespace Squid.Core.Services.Deployments.ServerTask;

/// <summary>
/// A task's steps read from its activity tree: each step node with its status and times, the targets its action nodes ran on, and the last error
/// line under it when it failed. Pure: the tree and those error lines are read by <see cref="IServerTaskStepReader"/>.
/// </summary>
public static class ServerTaskStepStatuses
{
    /// <summary>The step nodes in process order (a step started twice, by a resume, keeps one node).</summary>
    public static List<ServerTaskStepStatusDto> Of(IReadOnlyCollection<ActivityNode> nodes, IReadOnlyCollection<Persistence.Entities.Deployments.ServerTaskLog> lastErrors)
    {
        var lastErrorByNodeId = lastErrors.Where(l => l.ActivityNodeId.HasValue).ToDictionary(l => l.ActivityNodeId!.Value);
        var actionsByStep = nodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Action && n.ParentId.HasValue).GroupBy(n => n.ParentId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(n => n.StartedAt).ThenBy(n => n.Id).ToList());

        return nodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Step).OrderBy(n => n.SortOrder).ThenBy(n => n.Id).Select(step => StepOf(step, actionsByStep.GetValueOrDefault(step.Id) ?? [], lastErrorByNodeId)).ToList();
    }

    /// <summary>The nodes whose last error line a failed step shows: every failed step and the action nodes under it.</summary>
    public static List<long> ErrorSources(IReadOnlyCollection<ActivityNode> nodes)
    {
        var failedSteps = nodes.Where(n => n.NodeType == DeploymentActivityLogNodeType.Step && n.Status == DeploymentActivityLogNodeStatus.Failed).Select(n => n.Id).ToHashSet();

        return nodes.Where(n => failedSteps.Contains(n.Id) || (n.NodeType == DeploymentActivityLogNodeType.Action && n.ParentId is { } parent && failedSteps.Contains(parent))).Select(n => n.Id).ToList();
    }

    private static ServerTaskStepStatusDto StepOf(ActivityNode step, List<ActivityNode> actions, IReadOnlyDictionary<long, Persistence.Entities.Deployments.ServerTaskLog> lastErrorByNodeId)
    {
        var targets = actions.Select(a => ActivityNodeNames.TargetOf(a.Name)).Where(t => t != null).Distinct(StringComparer.Ordinal).ToList();

        return new ServerTaskStepStatusDto
        {
            Index = step.SortOrder,
            Name = step.Name,
            Status = step.Status,
            StartedAt = step.StartedAt,
            EndedAt = step.EndedAt,
            Targets = targets.Take(ServerTaskStepStatusDto.MaxTargetNames).ToList(),
            TargetCount = targets.Count,
            Error = step.Status == DeploymentActivityLogNodeStatus.Failed ? Cut(LastError(step, actions, lastErrorByNodeId)) : null
        };
    }

    // The error logged last, whether by the step or by one of its targets.
    private static string LastError(ActivityNode step, List<ActivityNode> actions, IReadOnlyDictionary<long, Persistence.Entities.Deployments.ServerTaskLog> lastErrorByNodeId) => actions.Select(a => a.Id).Prepend(step.Id).Where(lastErrorByNodeId.ContainsKey).Select(id => lastErrorByNodeId[id]).MaxBy(l => l.SequenceNumber)?.MessageText;

    internal static string Cut(string error) => error == null || error.Length <= ServerTaskStepStatusDto.MaxErrorLength ? error : error[..(ServerTaskStepStatusDto.MaxErrorLength - 1)] + "…";
}
