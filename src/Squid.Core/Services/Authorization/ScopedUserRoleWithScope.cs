using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>A scoped role and the project, project group and environment scope it carries (an empty set leaves that dimension open).</summary>
public sealed record ScopedUserRoleWithScope(ScopedUserRole Role, RoleScopeGrant Scope)
{
    /// <summary>The built-in Space Owner role, which reaches the private projects of its space.</summary>
    public bool IsSpaceOwner { get; init; }

    /// <summary>The scope, saying whether it makes its holder an owner of the whole space, who reaches the private projects too.</summary>
    public RoleScopeGrant EffectiveScope => OwnsWholeSpace ? Scope with { OwnsSpace = true, CoversPrivateProjects = true } : Scope;

    private bool OwnsWholeSpace => IsSpaceOwner && ResourceScopeRules.IsUnscoped(Scope);
}
