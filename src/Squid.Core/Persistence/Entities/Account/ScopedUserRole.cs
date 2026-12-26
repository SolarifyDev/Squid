namespace Squid.Core.Persistence.Entities.Account;

/// <summary>One role held by a team or by one person: exactly one of <see cref="TeamId"/> and <see cref="UserId"/> is set.</summary>
public class ScopedUserRole : IEntity<int>, IAuditable
{
    public int Id { get; set; }
    public int? TeamId { get; set; }
    public int? UserId { get; set; }
    public int UserRoleId { get; set; }
    public int? SpaceId { get; set; }

    /// <summary>Given on chosen projects or groups, so an empty list of them means none. Otherwise an empty list means all.</summary>
    public bool LimitedToProjects { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
