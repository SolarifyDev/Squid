using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Issues a one-time upload URL for a new version of an app's own package, for whoever may change the app but not the space's packages. The ticket is the one
/// <see cref="CreatePackageUploadTicketCommand"/> issues, bound to the app as well: everything that is asked here is asked again when the file arrives.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Get a one-time URL to upload a new version of an app's own package.")]
[NotPlannable("its answer is a one-time upload URL, which only a direct call hands back")]
[ChangeRisk(ChangeRisk.Low)]
public class CreateAppUploadTicketCommand : ICommand, ISpaceScoped, INamesUploadedFile
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>Optional: taken from the package's version rule when absent, as for a push.</summary>
    public string Version { get; set; }

    /// <summary>The exact size of the file in bytes; an upload of any other size is refused. Optional in page mode (with <see cref="Sha256"/>).</summary>
    public long? SizeBytes { get; set; }

    /// <summary>The SHA-256 of the file, 64 hex characters; an upload of any other content is refused. Optional in page mode (with <see cref="SizeBytes"/>).</summary>
    public string Sha256 { get; set; }

    /// <summary>Curl (default): the caller names the file. Page: for a caller without a shell, a person chooses the file on the upload page.</summary>
    public PackageUploadMode Mode { get; set; }
}

public class CreateAppUploadTicketResponse : SquidResponse<PackageUploadTicketDto>
{
}
