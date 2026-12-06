using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Delete a step from a deployment process.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteDeploymentStepCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentStep)]
    [FromRouteValue("id")]
    public List<int> Ids { get; set; } = new List<int>();

    /// <summary>
    /// The process the steps are deleted from, which only the canonical route's <c>{processId}</c> sets (it is not read from JSON, so the
    /// legacy body cannot name one); a step of another process is left alone and reported as failed.
    /// </summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int? ProcessId { get; set; }
}

public class DeleteDeploymentStepResponse : SquidResponse<DeleteDeploymentStepResponseData>
{
}

public class DeleteDeploymentStepResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; } = new List<int>();
}

