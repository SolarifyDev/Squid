using System.Collections.Concurrent;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Sends a message whose type is only known at run time through the ordinary generic <see cref="IMediator"/> calls, so it runs through the
/// same pipe as any other: a request with <c>RequestAsync</c>, a command with <c>SendAsync</c> (with its response type when its handler has one).
/// The closed method is built once per message and response type.
/// </summary>
public static class MediatorDispatch
{
    private static readonly ConcurrentDictionary<(Type Message, Type Response), Func<IMediator, object, CancellationToken, Task<object>>> Senders = new();

    public static Task<object> SendAsync(IMediator mediator, object message, Type responseType, CancellationToken ct) => Senders.GetOrAdd((message.GetType(), responseType), Build)(mediator, message, ct);

    private static Func<IMediator, object, CancellationToken, Task<object>> Build((Type Message, Type Response) key)
    {
        var method = typeof(MediatorDispatch).GetMethod(MethodName(key), BindingFlags.NonPublic | BindingFlags.Static)!;
        var closed = key.Response == null ? method.MakeGenericMethod(key.Message) : method.MakeGenericMethod(key.Message, key.Response);

        return (Func<IMediator, object, CancellationToken, Task<object>>)closed.CreateDelegate(typeof(Func<IMediator, object, CancellationToken, Task<object>>));
    }

    private static string MethodName((Type Message, Type Response) key)
    {
        if (typeof(IRequest).IsAssignableFrom(key.Message)) return nameof(RequestAsync);

        return key.Response == null ? nameof(SendWithoutResponseAsync) : nameof(SendWithResponseAsync);
    }

    private static async Task<object> RequestAsync<TRequest, TResponse>(IMediator mediator, object message, CancellationToken ct) where TRequest : IRequest where TResponse : class, IResponse => await mediator.RequestAsync<TRequest, TResponse>((TRequest)message, ct).ConfigureAwait(false);

    private static async Task<object> SendWithResponseAsync<TCommand, TResponse>(IMediator mediator, object message, CancellationToken ct) where TCommand : ICommand where TResponse : class, IResponse => await mediator.SendAsync<TCommand, TResponse>((TCommand)message, ct).ConfigureAwait(false);

    private static async Task<object> SendWithoutResponseAsync<TCommand>(IMediator mediator, object message, CancellationToken ct) where TCommand : ICommand
    {
        await mediator.SendAsync((TCommand)message, ct).ConfigureAwait(false);

        return null;
    }
}
