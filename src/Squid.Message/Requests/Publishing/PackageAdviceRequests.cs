using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.Message.Response;

namespace Squid.Message.Requests.Publishing;

/// <summary>For whoever may see the package.</summary>
[RequiresPermission(Permission.FeedView)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Get what the AI model suggested for a package version, and whether it can be asked.")]
public class GetPackageAdviceRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public string PackageId { get; set; }

    public string Version { get; set; }
}

public class GetPackageAdviceResponse : SquidResponse<PackageAdviceDto>
{
}

/// <summary>
/// System-triggered: whether whoever asked may still ask, with the permissions of <c>RequestPackageAdviceCommand</c>. Sent as that person right before anything goes to the model. Not exposed via a controller; it answers nothing
/// but that it was let through.
/// </summary>
[RequiresPermission(Permission.FeedView)]
[RequiresPermission(Permission.MachineView)]
[RequiresPermission(Permission.ProjectCreate, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[RequiresPermission(Permission.ReleaseCreate)]
[RequiresPermission(Permission.ReleaseEdit)]
[RequiresPermission(Permission.DeploymentCreate)]
[MessageSummary("Check that a person may still ask the AI model about a package.")]
public class CheckPackageAdviceAccessRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }
}

public class CheckPackageAdviceAccessResponse : SquidResponse
{
}
