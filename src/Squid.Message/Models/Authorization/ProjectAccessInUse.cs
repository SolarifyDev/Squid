namespace Squid.Message.Models.Authorization;

/// <summary>The spaces that hold a private project, those that hold one open to all their members, and which of them the caller's teams belong to. In every other space project access decides nothing.</summary>
public sealed record ProjectAccessInUse(IReadOnlySet<int> SpacesWithPrivateProjects, IReadOnlySet<int> SpacesWithOpenProjects, IReadOnlySet<int> SpacesOfTeams);
