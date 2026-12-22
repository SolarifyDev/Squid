namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>One role given to a caller's team: where it holds (a space, or everywhere when null) and what it is limited to.</summary>
public sealed record FrozenGrant(string Role, int? Space = FrozenWorld.Main, int[] Projects = null, int[] Groups = null, int[] Environments = null);

/// <summary>Somebody who calls Squid. Each grant sits on a team of its own, so several grants are several teams.</summary>
public sealed record FrozenCaller(string Name, params FrozenGrant[] Grants)
{
    public bool IsDisabled { get; init; }
    public bool IsService { get; init; }
    public bool HasTeamWithoutRole { get; init; }
    public bool IsInternal { get; init; }
    public bool IsUnidentified { get; init; }

    /// <summary>The grants sit on the built-in team every user belongs to, which belongs to no space.</summary>
    public bool ThroughEveryone { get; init; }

    /// <summary>The user owns the space through its owners team.</summary>
    public int? OwnersTeamOf { get; init; }
}
