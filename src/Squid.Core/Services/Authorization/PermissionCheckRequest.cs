using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization;

public class PermissionCheckRequest
{
    public int UserId { get; set; }
    public Permission Permission { get; set; }
    public int? SpaceId { get; set; }
    public int? ProjectId { get; set; }
    public int? EnvironmentId { get; set; }
    public int? ProjectGroupId { get; set; }

    /// <summary>Every resource placement the request acts on; each one must be covered by a role that grants the permission.</summary>
    public IReadOnlyList<ResourceScopeTarget> Targets { get; set; } = [];

    /// <summary>The request acts on every project of the space, private ones included, without naming them.</summary>
    public bool ActsOnEveryProject { get; set; }
}
