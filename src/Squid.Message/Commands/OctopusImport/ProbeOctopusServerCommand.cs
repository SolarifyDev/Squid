using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Response;

namespace Squid.Message.Commands.OctopusImport;

/// <summary>Checks that a URL and API key reach an Octopus server, lists its spaces and reports whether the key can read a whole space. Creates no session.</summary>
[RequiresPermission(Permission.ProjectCreate)]
[SpaceLevelResource("an Octopus import acts on a whole space; confirmation checks the permission of every resource kind it writes", ActsOnEveryProject = true)]
[MessageSummary("Check that an Octopus server URL and API key work and list its spaces.")]
[ChangeRisk(ChangeRisk.Medium)]
public class ProbeOctopusServerCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public string ServerUrl { get; set; }

    [SecretField] public string ApiKey { get; set; }

    /// <summary>The Octopus space whose permissions the probe reports; the server's default space when empty.</summary>
    public string OctopusSpaceId { get; set; }
}

public class ProbeOctopusServerResponse : SquidResponse<OctopusServerProbeDto>
{
}
