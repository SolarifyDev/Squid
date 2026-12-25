using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Deployment;

[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Deploy a release to an environment.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateDeploymentCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    public int ReleaseId { get; set; }

    /// <summary>The version the caller means; the deployment is refused when <see cref="ReleaseId"/> is not a release of that version. Empty: not checked.</summary>
    public string ReleaseVersion { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public int EnvironmentId { get; set; }

    public string Name { get; set; }

    public string Comments { get; set; }

    public bool ForcePackageDownload { get; set; }

    public bool ForcePackageRedeployment { get; set; }

    public bool UseGuidedFailure { get; set; }

    public DateTimeOffset? QueueTime { get; set; }

    public DateTimeOffset? QueueTimeExpiry { get; set; }

    public Dictionary<string, string> FormValues { get; set; } = new();

    /// <summary>
    /// The values of sensitive prompted variables, by variable name: stored encrypted, never echoed back or logged. In a plan each value is a
    /// <c>{"$secret": …}</c> a person enters on Squid's own page. A name given here and in <see cref="FormValues"/> takes this value.
    /// </summary>
    [SecretField]
    public Dictionary<string, string> SensitiveFormValues { get; set; }

    public List<string> SpecificMachineIds { get; set; } = new();

    public List<string> ExcludedMachineIds { get; set; } = new();

    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public List<int> SkipActionIds { get; set; } = new();
}

public class CreateDeploymentResponse : SquidResponse<CreateDeploymentResponseData>
{
}

public class CreateDeploymentResponseData
{
    public DeploymentDto Deployment { get; set; }

    public int TaskId { get; set; }
}
