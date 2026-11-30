using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>
/// Tracks, for the message being handled, whose scope narrows the lists it reads. The authorization pipeline enters a frame before a
/// message runs and exits it afterwards, so a message sent from inside another handler narrows by its own permission and then hands back.
/// </summary>
public interface IResourceScopeContext : IScopedDependency
{
    void Enter(object message, ResourceScopeFrame frame);

    void Exit(object message);
}
