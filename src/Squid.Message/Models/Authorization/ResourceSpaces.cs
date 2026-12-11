namespace Squid.Message.Models.Authorization;

/// <summary>
/// Where the resources a message acts on belong: the distinct spaces, and whether any of them is a system resource — one of no space whose
/// kind makes that mean "shared by every space" (a system team, or a role assignment of one) rather than merely unbound. Ids that match
/// nothing add to neither.
/// </summary>
public sealed record ResourceSpaces(IReadOnlyCollection<int> SpaceIds, bool IncludesSystem);
