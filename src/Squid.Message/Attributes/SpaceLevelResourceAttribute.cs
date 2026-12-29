namespace Squid.Message.Attributes;

/// <summary>
/// Declares that a permissioned message is intentionally checked at space level only: it acts on nothing a role's project, project group or
/// environment scope restricts (feeds, accounts, users, teams, system settings), or it is a list whose results are narrowed to the caller's
/// scope by the list query itself. The reason says which.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SpaceLevelResourceAttribute(string reason) : Attribute
{
    public string Reason { get; } = reason;

    /// <summary>True for a message that reads or writes every project of the space: refused to whoever a private project of the space is hidden from.</summary>
    public bool ActsOnEveryProject { get; init; }
}
