using Squid.Core.Services.OctopusImport.Octopus;

namespace Squid.Core.Services.OctopusImport;

public sealed record OctopusImportDestinationResource(
    int Id,
    int SpaceId,
    OctopusResourceKind Kind,
    string Name,
    string Slug,
    DateTimeOffset LastModifiedDate)
{
    /// <summary>True for Squid built-in rows (teams and each space's built-in package feed); Octopus built-ins map onto these by identity, not by name.</summary>
    public bool IsBuiltIn { get; init; }

    /// <summary>Current member count of a destination team (null for every other kind). Reusing a team grants approval to these members.</summary>
    public int? MemberCount { get; init; }

    /// <summary>Fingerprint of WHO the members of a destination team are (null for every other kind); see <see cref="OctopusImportTeamMembership"/>.</summary>
    public string MemberFingerprint { get; init; }

    /// <summary>The variable set a destination project or library variable set owns (null for every other kind).</summary>
    public int? VariableSetId { get; init; }

    /// <summary>The project a destination channel belongs to (null for every other kind): a channel's name is unique only within its project.</summary>
    public int? ProjectId { get; init; }
}
