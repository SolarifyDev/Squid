using System.Collections;
using System.Collections.Concurrent;
using Squid.Message.Attributes;

namespace Squid.Core.Services.Secrets.Reveal;

/// <summary>One <see cref="RevealedToPersonAttribute"/> value found in an answer: the object it is on, its property, its link property and its path.</summary>
public sealed record RevealedField(object Owner, PropertyInfo Value, PropertyInfo Link, string Label, string Path);

/// <summary>
/// Finds every <see cref="RevealedToPersonAttribute"/> value of an answer that holds text, through nested message models and their collections. A
/// property declared <c>object</c> is not followed: what it holds (an applied plan's operation data) was answered by its own call, which revealed
/// it already. Whether a type can hold one at all is decided once per type from the declared types, so an answer that cannot costs one lookup.
/// </summary>
public static class RevealedFields
{
    private const int MaxDepth = 16;

    private static readonly Assembly MessageAssembly = typeof(RevealedToPersonAttribute).Assembly;

    private static readonly ConcurrentDictionary<Type, bool> Reaching = new();

    private static readonly Lazy<HashSet<Type>> Revealing = new(() => HandledPairs().Where(p => CanHoldOne(p.Response)).Select(p => p.Message).ToHashSet());

    private static readonly string[] HandlerNames = ["ICommandHandler`2", "IRequestHandler`2"];

    public static IReadOnlyList<RevealedField> Of(object answer)
    {
        var found = new List<RevealedField>();

        if (answer != null && CanHoldOne(answer.GetType())) Walk(answer, string.Empty, 0, found, new HashSet<object>(ReferenceEqualityComparer.Instance));

        return found;
    }

    /// <summary>Whether a value of <paramref name="type"/> can hold a <see cref="RevealedToPersonAttribute"/> value anywhere inside.</summary>
    public static bool CanHoldOne(Type type) => Reaching.GetOrAdd(type, static t => Reachable(t).Any(r => ModelProperties(r).Any(IsRevealed)));

    /// <summary>Whether a handler of this server answers <paramref name="messageType"/> with a response that can hold one.</summary>
    public static bool CanBeAnsweredWithOne(Type messageType) => Revealing.Value.Contains(messageType);

    // Every (message, response) a handler of this assembly declares, read off its handler interfaces.
    private static IEnumerable<(Type Message, Type Response)> HandledPairs() => typeof(RevealedFields).Assembly.GetTypes()
        .Where(t => t is { IsClass: true, IsAbstract: false })
        .SelectMany(t => t.GetInterfaces())
        .Where(i => i.IsGenericType && HandlerNames.Contains(i.GetGenericTypeDefinition().Name))
        .Select(i => (i.GetGenericArguments()[0], i.GetGenericArguments()[1]));

    private static void Walk(object value, string path, int depth, List<RevealedField> found, HashSet<object> seen)
    {
        if (value == null || depth > MaxDepth || !seen.Add(value)) return;

        if (value is IEnumerable items and not string)
        {
            WalkItems(items, path, depth, found, seen);
            return;
        }

        if (!IsModel(value.GetType())) return;

        foreach (var property in ModelProperties(value.GetType())) Visit(value, property, path, depth, found, seen);
    }

    private static void WalkItems(IEnumerable items, string path, int depth, List<RevealedField> found, HashSet<object> seen)
    {
        var index = 0;

        foreach (var item in items) Walk(item, $"{path}/{index++}", depth + 1, found, seen);
    }

    private static void Visit(object owner, PropertyInfo property, string path, int depth, List<RevealedField> found, HashSet<object> seen)
    {
        if (property.GetCustomAttribute<RevealedToPersonAttribute>() is { } revealed)
        {
            AddWhenHeld(owner, property, revealed, $"{path}/{property.Name}", found);
            return;
        }

        if (property.PropertyType != typeof(object) && Unwrapped(property.PropertyType).Any(CanHoldOne)) Walk(property.GetValue(owner), $"{path}/{property.Name}", depth + 1, found, seen);
    }

    private static void AddWhenHeld(object owner, PropertyInfo property, RevealedToPersonAttribute revealed, string path, List<RevealedField> found)
    {
        if (property.GetValue(owner) is not string { Length: > 0 }) return;

        var link = owner.GetType().GetProperty(revealed.LinkProperty) ?? throw new InvalidOperationException($"{owner.GetType().Name}.{property.Name} names {revealed.LinkProperty} as its link property, which it does not have");

        found.Add(new RevealedField(owner, property, link, revealed.Label ?? property.Name, path));
    }

    private static bool IsRevealed(PropertyInfo property) => property.IsDefined(typeof(RevealedToPersonAttribute), true);

    private static bool IsModel(Type type) => type.IsClass && type.Assembly == MessageAssembly;

    private static IEnumerable<PropertyInfo> ModelProperties(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0);

    // The message models a type reaches through its declared property types (an element, a generic argument, a base type), itself included.
    private static IEnumerable<Type> Reachable(Type root)
    {
        var seen = new HashSet<Type>();
        var pending = new Queue<Type>(Unwrapped(root));

        while (pending.Count > 0)
        {
            var type = pending.Dequeue();

            if (!IsModel(type) || !seen.Add(type)) continue;

            foreach (var next in ModelProperties(type).Select(p => p.PropertyType).Where(t => t != typeof(object)).Append(type.BaseType).Where(t => t != null).SelectMany(Unwrapped)) pending.Enqueue(next);
        }

        return seen;
    }

    private static IEnumerable<Type> Unwrapped(Type type)
    {
        if (type.IsArray) return Unwrapped(type.GetElementType()!);

        return type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrapped).Prepend(type) : [type];
    }
}
