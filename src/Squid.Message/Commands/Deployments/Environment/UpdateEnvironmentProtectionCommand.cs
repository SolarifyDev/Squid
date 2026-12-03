using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Environment;

/// <summary>
/// The only way to change whether an environment is protected. <see cref="UpdateEnvironmentCommand"/> replaces an environment whole, so a
/// client that does not know the flag would clear it there; here the flag is the whole request.
/// </summary>
[RequiresPermission(Permission.EnvironmentEdit)]
[MessageSummary("Mark an environment as protected or unprotected.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
public class UpdateEnvironmentProtectionCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Environment)]
    public int Id { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public bool IsProtected { get; set; }
}

public class UpdateEnvironmentProtectionResponse : SquidResponse<UpdateEnvironmentProtectionResponseData>
{
}

public class UpdateEnvironmentProtectionResponseData
{
    public EnvironmentDto Environment { get; set; }
}
