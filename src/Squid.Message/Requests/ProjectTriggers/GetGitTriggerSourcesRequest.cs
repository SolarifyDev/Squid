using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.ProjectTriggers;

[RequiresPermission(Permission.ProjectView)]
[MessageSummary("List the Git repository sources referenced by a project's deployment process.")]
public sealed class GetGitTriggerSourcesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public string Keyword { get; set; }

    public int? Take { get; set; }
}

public sealed class GetGitTriggerSourcesResponse : SquidResponse<GetGitTriggerSourcesResponseData>
{
}

public sealed class GetGitTriggerSourcesResponseData
{
    public List<GitTriggerSourceItem> Items { get; set; } = new();

    public int TotalCount { get; set; }
}

public sealed class GitTriggerSourceItem
{
    /// <summary>Stable identifier derived from the deployment action. Not an Octopus deployment action slug.</summary>
    public string DeploymentActionSlug { get; set; }

    public int DeploymentActionId { get; set; }

    public List<int> DeploymentActionIds { get; set; } = new();

    public int StepId { get; set; }

    public List<int> StepIds { get; set; } = new();

    public string StepName { get; set; }

    public List<string> StepNames { get; set; } = new();

    public string ActionName { get; set; }

    public List<string> ActionNames { get; set; } = new();

    public string GitDependencyName { get; set; }

    public string RepositoryUrl { get; set; }

    /// <summary>Explicit short reference from the process, or null when a branch must be selected.</summary>
    public string DefaultBranch { get; set; }

    /// <summary>The source has a usable URL and branch format. Discovery does not contact the remote.</summary>
    public bool IsAvailable { get; set; }

    public string UnavailableReason { get; set; }
}
