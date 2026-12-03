using System.Collections.Concurrent;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// Which messages act in a space, read from what each message already declares: it names a space (<c>ISpaceScoped</c>), it names resources
/// that sit in one (<c>[ResourceScope]</c>), or a property locates its space (<c>[LocatesSpace]</c>: a space id, or a resource whose space it
/// is). For an AI agent such a message must resolve to at least one concrete space, or it is refused: a space of 0 or none is never read as the
/// default space or as every space. Any other message is server-level (users, roles, API keys, package stores, server settings), has no space
/// policy, and keeps the server defaults; the guard test pins that list, so a new message is classified on purpose.
/// </summary>
public static class AgentSpaceRule
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<(PropertyInfo Property, ResourceKind? Kind)>> Locators = new();

    public static bool IsSpaceLevel(Type messageType) => typeof(ISpaceScoped).IsAssignableFrom(messageType) || MessageScopeDeclarations.For(messageType).Count > 0 || LocatorsOf(messageType).Count > 0;

    /// <summary>The message's own properties that locate its space (<see cref="LocatesSpaceAttribute"/>): a space id when the kind is null, else the id of a resource of that kind.</summary>
    public static IReadOnlyList<(PropertyInfo Property, ResourceKind? Kind)> LocatorsOf(Type messageType) => Locators.GetOrAdd(messageType, type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => (Property: p, Attribute: p.GetCustomAttribute<LocatesSpaceAttribute>())).Where(p => p.Attribute != null).Select(p => (p.Property, p.Attribute.Kind)).ToList());

    /// <summary>The ids a locating property holds (0 and below name nothing).</summary>
    public static IEnumerable<int> ReadIds(PropertyInfo property, object message)
    {
        IEnumerable<int> ids = property.GetValue(message) switch
        {
            int id => [id],
            IEnumerable<int> many => many,
            _ => []
        };

        return ids.Where(id => id > 0).Distinct();
    }
}
