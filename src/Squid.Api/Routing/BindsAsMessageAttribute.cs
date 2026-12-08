namespace Squid.Api.Routing;

/// <summary>
/// On an action that builds its message itself: it builds it exactly as the operation binder would bind it from the same request (each action
/// argument is the message property of the same name and type, taken from the route or the query string). Plans and MCP may then bind the
/// operation's message, while the action's own binding, its OpenAPI description and its wire behaviour stay as they are. A guard checks that
/// every marked action's arguments are such properties.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BindsAsMessageAttribute : Attribute
{
}
