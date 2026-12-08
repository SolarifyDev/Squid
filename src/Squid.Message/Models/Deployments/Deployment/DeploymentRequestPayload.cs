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

    /// <summary>The values of sensitive prompted variables, by variable name; a stored deployment holds them encrypted. Absent when there are none.</summary>
    [SecretField]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string> SensitiveFormValues { get; set; }

    /// <summary>
    /// Set by the server on a deployment an AI agent created: its run refuses a required prompted variable with no value. Any other deployment
    /// only logs a warning for one, as the run always behaved. Absent (false) unless set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EnforcePrompts { get; set; }

    [ResourceScopeExempt("deployment targets inside the deployment's environment; the planner only picks machines of that environment")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> SpecificMachineIds { get; set; } = new();

    [ResourceScopeExempt("deployment targets inside the deployment's environment; the planner only picks machines of that environment")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> ExcludedMachineIds { get; set; } = new();

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> SkipActionIds { get; set; } = new();
}
