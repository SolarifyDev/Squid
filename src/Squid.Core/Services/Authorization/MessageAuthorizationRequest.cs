using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>
/// One message's authorization: the caller, the space, every permission the message requires, and how to find the resources it acts on.
/// The targets are resolved only when some granting role is restricted, so unrestricted callers never pay for the lookup.
/// </summary>
public sealed record MessageAuthorizationRequest(int UserId, int? SpaceId, IReadOnlyList<Permission> Permissions, Func<CancellationToken, Task<IReadOnlyList<ResourceScopeTarget>>> ResolveTargets);
