using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Release;

[RequiresPermission(Permission.ReleaseView)]
[MessageSummary("Get a release with its packages and deployments.")]
public class GetReleaseDetailRequest : IRequest, ISpaceScoped
{
    public bool IncludeDeploymentSummary { get; set; }
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Release)]
    [FromRouteValue("id")]
    public int ReleaseId { get; set; }
}

public class GetReleaseDetailResponse : SquidResponse<ReleaseDetailDto>
{
}

public class ReleaseDetailDto
{
    public int Id { get; set; }
    public string Version { get; set; }
    public int ProjectId { get; set; }
    public int ChannelId { get; set; }
    public int SpaceId { get; set; }
    public DateTimeOffset CreatedDate { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DeploymentCount { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string DeploymentVersion { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> DeploymentEnvironments { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasHiddenEnvironments { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanDelete { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string DeletionBlockedReason { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsImportedRelease { get; set; }

    public List<SelectedPackageDto> SelectedPackages { get; set; }
}
