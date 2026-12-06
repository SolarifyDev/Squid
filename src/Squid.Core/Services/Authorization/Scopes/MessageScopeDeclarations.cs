using System.Collections;
using System.Collections.Concurrent;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Scopes;

/// <summary>One <see cref="ResourceScopeAttribute"/> reachable from a message type: its kind, its property path and how to read its ids.</summary>
public sealed record ResourceScopeDeclaration(ResourceKind Kind, string Path, Func<object, IEnumerable<int>> ReadIds);

/// <summary>
/// Finds every <see cref="ResourceScopeAttribute"/> a message type declares, on its own properties and on the properties of the Squid.Message
/// models it holds (directly or in collections), to a bounded depth. Computed once per message type. <see cref="ReferencesFor"/> finds the
/// <see cref="ReferencesResourceAttribute"/> declarations the same way.
/// </summary>
public static class MessageScopeDeclarations
{
    public const int MaxDepth = 5;

    private static readonly Assembly MessageAssembly = typeof(ResourceScopeAttribute).Assembly;
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<ResourceScopeDeclaration>> Cache = new();
    private static readonly ConcurrentDictionary<Type, IReadOnlyList<ResourceScopeDeclaration>> ReferenceCache = new();

    private sealed record Step(Type MessageType, Type Type, Func<object, IEnumerable<object>> Reach, string Path, int Depth, Func<PropertyInfo, ResourceKind?> Declared);

    public static IReadOnlyList<ResourceScopeDeclaration> For(Type messageType) => Cache.GetOrAdd(messageType, type => Discover(type, property => property.GetCustomAttribute<ResourceScopeAttribute>()?.Kind));

    /// <summary>The resources a message reaches without naming them for authorization (<see cref="ReferencesResourceAttribute"/>), found like <see cref="For"/>.</summary>
    public static IReadOnlyList<ResourceScopeDeclaration> ReferencesFor(Type messageType) => ReferenceCache.GetOrAdd(messageType, type => Discover(type, property => property.GetCustomAttribute<ReferencesResourceAttribute>()?.Kind));

    public static IEnumerable<int> ReadIds(ResourceScopeDeclaration declaration, object message) => declaration.ReadIds(message).Where(id => id > 0).Distinct();

    /// <summary>The element type when <paramref name="type"/> is a collection (other than a string), otherwise null.</summary>
    public static Type ElementTypeOf(Type type)
    {
        if (type == typeof(string)) return null;
        if (type.IsArray) return type.GetElementType();

        var enumerable = type.GetInterfaces().Append(type).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));

        return enumerable?.GetGenericArguments()[0];
    }

    /// <summary>A Squid.Message model the discovery descends into.</summary>
    public static bool IsMessageModel(Type type) => type is { IsClass: true } && type != typeof(string) && type.Assembly == MessageAssembly;

    public static IEnumerable<PropertyInfo> ScannableProperties(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0);

    private static IReadOnlyList<ResourceScopeDeclaration> Discover(Type messageType, Func<PropertyInfo, ResourceKind?> declared)
    {
        var found = new List<ResourceScopeDeclaration>();

        Walk(new Step(messageType, messageType, message => [message], string.Empty, 0, declared), found);

        return found;
    }

    private static void Walk(Step step, List<ResourceScopeDeclaration> found)
    {
        foreach (var property in ScannableProperties(step.Type))
        {
            var kind = step.Declared(property);

            if (kind != null) found.Add(Declare(step, property, kind.Value));
            else Descend(step, property, found);
        }
    }

    private static void Descend(Step step, PropertyInfo property, List<ResourceScopeDeclaration> found)
    {
        if (step.Depth >= MaxDepth) return;

        var elementType = ElementTypeOf(property.PropertyType);
        var modelType = elementType ?? property.PropertyType;

        if (!IsMessageModel(modelType)) return;

        Walk(new Step(step.MessageType, modelType, ReachChildren(step.Reach, property, elementType != null), $"{step.Path}{property.Name}{(elementType != null ? "[]" : string.Empty)}.", step.Depth + 1, step.Declared), found);
    }

    private static Func<object, IEnumerable<object>> ReachChildren(Func<object, IEnumerable<object>> reach, PropertyInfo property, bool isCollection)
    {
        if (isCollection) return message => reach(message).SelectMany(owner => property.GetValue(owner) is IEnumerable items ? items.Cast<object>() : []).Where(item => item != null);

        return message => reach(message).Select(property.GetValue).Where(value => value != null);
    }

    private static ResourceScopeDeclaration Declare(Step step, PropertyInfo property, ResourceKind kind)
    {
        var path = step.Path + property.Name;

        if (!IsIdType(property.PropertyType))
            throw new InvalidResourceScopeDeclarationException(step.MessageType, path, property.PropertyType);

        return new ResourceScopeDeclaration(kind, path, message => step.Reach(message).SelectMany(owner => IdsOf(property.GetValue(owner))));
    }

    private static bool IsIdType(Type type) => IsIdScalar(type) || (ElementTypeOf(type) is { } element && IsIdScalar(element));

    private static bool IsIdScalar(Type type) => type == typeof(int) || type == typeof(int?);

    private static IEnumerable<int> IdsOf(object value) => value switch
    {
        int id => [id],
        IEnumerable<int> ids => ids,
        IEnumerable<int?> ids => ids.Where(id => id.HasValue).Select(id => id.Value),
        _ => []
    };
}
