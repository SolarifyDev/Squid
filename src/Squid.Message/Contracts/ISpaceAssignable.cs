namespace Squid.Message.Contracts;

/// <summary>
/// A space-scoped message whose space sits in its body (a project's, a channel's) instead of a <c>SpaceId</c> of its own. Whoever fills the
/// space of a message it sends (a plan, with the space it works in) fills it through here; a message without its body is left as it is.
/// </summary>
public interface ISpaceAssignable : ISpaceScoped
{
    void AssignSpace(int spaceId);
}
