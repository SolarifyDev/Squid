using System.Reflection;
using Mediator.Net.Contracts;

namespace Squid.Api.OpenApi;

/// <summary>
/// Which Mediator message produces which response type, read once off the handlers (<c>IRequestHandler&lt;TRequest, TResponse&gt;</c> and
/// <c>ICommandHandler&lt;TCommand, TResponse&gt;</c>). A response type that exactly one message produces names that message; a shared one names none.
/// </summary>
public sealed class MediatorMessageCatalog
{
    private static readonly Type[] HandlerDefinitions = [typeof(IRequestHandler<,>), typeof(ICommandHandler<,>)];

    private readonly ILookup<Type, Type> _messagesByResponse;

    public MediatorMessageCatalog(IEnumerable<(Type Message, Type Response)> handled)
    {
        _messagesByResponse = handled.Distinct().ToLookup(h => h.Response, h => h.Message);
    }

    public static MediatorMessageCatalog FromHandlers(Assembly assembly) => new(assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract).SelectMany(HandledPairs));

    /// <summary>The one message whose handler answers <paramref name="response"/>; null when none or several do.</summary>
    public Type MessageProducing(Type response)
    {
        if (response == null) return null;

        var messages = _messagesByResponse[response].ToList();

        return messages.Count == 1 ? messages[0] : null;
    }

    private static IEnumerable<(Type Message, Type Response)> HandledPairs(Type handler) => handler.GetInterfaces().Where(IsHandlerWithResponse).Select(i => (i.GetGenericArguments()[0], i.GetGenericArguments()[1]));

    private static bool IsHandlerWithResponse(Type type) => type.IsGenericType && HandlerDefinitions.Contains(type.GetGenericTypeDefinition());
}
