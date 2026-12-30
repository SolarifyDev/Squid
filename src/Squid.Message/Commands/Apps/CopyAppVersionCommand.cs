using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Stores a version of an app's own package again under the next free name, for a run that has to publish the same files with settings that version's release does not have, and makes it the version of the run. Sent by the run
/// alone, as whoever started it, and not exposed via a controller.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[HumanOnly]
[MessageSummary("Store a version of an app's package again, to publish it with other settings.")]
[NotPlannable("only a run sends it, for itself")]
[ChangeRisk(ChangeRisk.Medium)]
public class CopyAppVersionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public string Version { get; set; }

    /// <summary>The file the version has to hold; null when the run never knew it.</summary>
    public string PackageSha256 { get; set; }

    /// <summary>The run it is for, and the claim that has to hold it.</summary>
    [ResourceScopeExempt("only the server that works on the run sends it, and it changes no run but the one that claim holds")]
    public int RunId { get; set; }

    public int Claim { get; set; }
}

public class CopyAppVersionResponse : SquidResponse<CopyAppVersionResponseData>
{
}

public class CopyAppVersionResponseData
{
    /// <summary>Null when the claim no longer holds the run; nothing was stored then.</summary>
    public string Version { get; set; }
}
