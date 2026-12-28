using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>Takes back a version the caller has just uploaded to an app: within the hour, while it is the newest one and no release uses it. Refused (409) for any other version.</summary>
[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Delete a version just uploaded to an app that no release uses.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteAppVersionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public string Version { get; set; }
}

public class DeleteAppVersionResponse : SquidResponse<DeleteBuiltInPackageVersionResponseData>
{
}
