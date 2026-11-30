using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Deployment;

public class DeploymentRequestPayload
{
    [ResourceScope(ResourceKind.Release)]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int ReleaseId { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int EnvironmentId { get; set; }

    public string Name { get; set; }

    public string Comments { get; set; }

    public bool ForcePackageDownload { get; set; }

    public bool ForcePackageRedeployment { get; set; }

    public bool UseGuidedFailure { get; set; }

    public DateTimeOffset? QueueTime { get; set; }

    public DateTimeOffset? QueueTimeExpiry { get; set; }

    public Dictionary<string, string> FormValues { get; set; } = new();

    [ResourceScopeExempt("deployment targets inside the deployment's environment; the planner only picks machines of that environment")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> SpecificMachineIds { get; set; } = new();

    [ResourceScopeExempt("deployment targets inside the deployment's environment; the planner only picks machines of that environment")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> ExcludedMachineIds { get; set; } = new();

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> SkipActionIds { get; set; } = new();
}
