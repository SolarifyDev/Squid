using System.Reflection;
using Squid.Message.Contracts;

namespace Squid.Core.Services.Messaging;

/// <summary>
/// Fills the space of a space-scoped message: its own <c>SpaceId</c>, or the space in its body for a message that says how
/// (<see cref="ISpaceAssignable"/>). The one way a plan and an MCP tool put the space they work in into the messages they send, so a message
/// whose space sits in its body (a project, a channel) is decided, authorized and checked in that space like any other.
/// </summary>
public static class MessageSpaces
{
    /// <summary>Whether a message of <paramref name="messageType"/> has a space that can be filled.</summary>
    public static bool CanAssign(Type messageType) => typeof(ISpaceAssignable).IsAssignableFrom(messageType) || OwnSpaceOf(messageType) != null;

    /// <summary>Sets the space of <paramref name="message"/> to <paramref name="spaceId"/>; a message that has none to fill is left as it is.</summary>
    public static void Assign(object message, int spaceId)
    {
        if (message is ISpaceAssignable assignable)
        {
            assignable.AssignSpace(spaceId);
            return;
        }

        var property = OwnSpaceOf(message.GetType());

        property?.SetValue(message, property.PropertyType == typeof(int) ? spaceId : (int?)spaceId);
    }

    private static PropertyInfo OwnSpaceOf(Type messageType) => typeof(ISpaceScoped).IsAssignableFrom(messageType) && messageType.GetProperty(nameof(ISpaceScoped.SpaceId), BindingFlags.Public | BindingFlags.Instance) is { CanWrite: true } property && (property.PropertyType == typeof(int) || property.PropertyType == typeof(int?)) ? property : null;
}
