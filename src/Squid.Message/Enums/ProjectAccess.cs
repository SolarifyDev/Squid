using System.Text.Json.Serialization;

namespace Squid.Message.Enums;

/// <summary>Who a project is open to, besides the people and teams given a role on it. Stored as its number.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProjectAccess
{
    /// <summary>Everyone holding a role on the space or on the project's group, as far as that role goes.</summary>
    FollowsSpace = 0,

    /// <summary>Nobody else: roles held on the space or the group do not count. Space owners and system administrators still have access.</summary>
    Private = 1,

    /// <summary>As <see cref="FollowsSpace"/>, and every member of the space can see it.</summary>
    Open = 2
}
