namespace Squid.Message.Models.Authorization;

/// <summary>
/// Where one resource sits, as far as role scopes are concerned: its project (with that project's group), or a project group on its own,
/// and its environment. Null means the resource is not bound to that kind.
/// </summary>
public sealed record ResourceScopeTarget(int? ProjectId = null, int? ProjectGroupId = null, int? EnvironmentId = null);
