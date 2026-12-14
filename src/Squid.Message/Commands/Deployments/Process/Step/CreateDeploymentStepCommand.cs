using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Process.Step;

[RequiresPermission(Permission.ProcessEdit, InRunbookContext = Permission.RunbookEdit)]
[MessageSummary("Add a step to a deployment process.")]
[ChangeRisk(ChangeRisk.Medium)]
[SeeAlso(StepTypeHints.DescribeActions)]
public class CreateDeploymentStepCommand : ICommand, IRunbookProcessScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.DeploymentProcess)]
    public int ProcessId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
    [ResourceScope(ResourceKind.Runbook)]
    public int? RunbookId { get; set; }

    public CreateOrUpdateDeploymentStepModel Step { get; set; }
}

public class CreateDeploymentStepResponse : SquidResponse<DeploymentStepDto>, IHasWarnings
{
    /// <summary>What the step's actions do not match in their types' specs (unknown keys, unrecognised values). Null when nothing; an AI agent's step is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}
