using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Process;

[RequiresPermission(Permission.ProcessView)]
[MessageSummary("List the packages a project's deployment process uses.")]
public class GetPackageReferencesRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
    [ResourceScope(ResourceKind.Channel)]
    public int? ChannelId { get; set; }
}

public class GetPackageReferencesResponse : SquidResponse<GetPackageReferencesResponseData>
{
}

public class GetPackageReferencesResponseData
{
    public List<PackageReferenceItem> PackageReferences { get; set; } = new();
}

public class PackageReferenceItem
{
    public string ActionName { get; set; }
    public string PackageReferenceName { get; set; }
    public string PackageId { get; set; }
    public int FeedId { get; set; }
    public string FeedName { get; set; }
    public string LastReleaseVersion { get; set; }

    /// <summary>Whether the deployment step that owns this reference is disabled.</summary>
    public bool StepIsDisabled { get; set; }
}
