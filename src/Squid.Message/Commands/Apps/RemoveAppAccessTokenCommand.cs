using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>Forgets the access token Squid keeps for an app's private repository, also one that an open run was given. What is online stays. Does nothing when there is none.</summary>
[RequiresPermission(Permission.ProcessEdit)]
[HumanOnly]
[MessageSummary("Remove the access token kept for an app's private repository.")]
[ChangeRisk(ChangeRisk.Medium)]
public class RemoveAppAccessTokenCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
}

public class RemoveAppAccessTokenResponse : SquidResponse
{
}
