using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

/// <summary>A scoped role and the project, project group and environment scope it carries (an empty set leaves that dimension open).</summary>
public sealed record ScopedUserRoleWithScope(ScopedUserRole Role, RoleScopeGrant Scope);
