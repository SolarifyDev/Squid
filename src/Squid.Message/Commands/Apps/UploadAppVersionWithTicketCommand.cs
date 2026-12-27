using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Stores a file uploaded with a one-time ticket that was issued for an app (<see cref="CreateAppUploadTicketCommand"/>), on behalf of the caller it was issued to. Sent only by the upload endpoint,
/// which reads the project from the signed ticket.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Upload a new version of an app's own package with a one-time upload ticket.")]
[NotPlannable("its body is the package stream, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class UploadAppVersionWithTicketCommand : TicketedPackageUpload, ICommand, ISpaceScoped
{
    int? ISpaceScoped.SpaceId => SpaceId;

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class UploadAppVersionWithTicketResponse : SquidResponse<PushBuiltInPackageResponseData>
{
}
