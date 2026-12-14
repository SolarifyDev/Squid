using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit, InRunbookContext = Permission.RunbookEdit)]
[MessageSummary("Update a step of a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
[SeeAlso(StepTypeHints.DescribeActions)]
public class UpdateDeploymentStepCommand : ICommand, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentStep)]
    public int Id { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }

    /// <summary>
    /// The process the step is replaced under, which only the canonical route's <c>{processId}</c> sets (it is not read from JSON, so the
    /// legacy body cannot name one); a step of another process is not found.
    /// </summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int? ProcessId { get; set; }

    public CreateOrUpdateDeploymentStepModel Step { get; set; }
}

public class UpdateDeploymentStepResponse : SquidResponse<DeploymentStepDto>, IHasWarnings
{
    /// <summary>What the step's actions do not match in their types' specs (unknown keys, unrecognised values). Null when nothing; an AI agent's step is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}
