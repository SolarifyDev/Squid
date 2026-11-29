using System.Reflection;
using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Microsoft.AspNetCore.Http;

namespace Squid.Core.Middlewares.SpaceScope;

public class SpaceIdInjectionSpecification<TContext> : IPipeSpecification<TContext>
    where TContext : IContext<IMessage>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SpaceIdInjectionSpecification(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        if (context.Message is not Message.Contracts.ISpaceScoped) return Task.CompletedTask;

        var prop = context.Message.GetType().GetProperty("SpaceId", BindingFlags.Public | BindingFlags.Instance);
        if (prop == null || !prop.CanWrite) return Task.CompletedTask;

        // Both numeric shapes accept the header when SpaceId is unset (zero or null).
        if (prop.PropertyType == typeof(int?))
            return TryInjectNullableInt(context, prop);

        if (prop.PropertyType == typeof(int))
            return TryInjectNonNullableInt(context, prop);

        return Task.CompletedTask;
    }

    private Task TryInjectNullableInt(TContext context, PropertyInfo prop)
    {
        var currentValue = (int?)prop.GetValue(context.Message);
        if (currentValue.HasValue && currentValue.Value != 0) return Task.CompletedTask;

        if (!TryReadHeaderSpaceId(out var spaceId)) return Task.CompletedTask;

        prop.SetValue(context.Message, (int?)spaceId);
        return Task.CompletedTask;
    }

    private Task TryInjectNonNullableInt(TContext context, PropertyInfo prop)
    {
        var currentValue = (int)prop.GetValue(context.Message)!;
        if (currentValue != 0) return Task.CompletedTask;

        if (!TryReadHeaderSpaceId(out var spaceId)) return Task.CompletedTask;

        prop.SetValue(context.Message, spaceId);
        return Task.CompletedTask;
    }

    private bool TryReadHeaderSpaceId(out int spaceId)
    {
        spaceId = 0;
        var headerValue = _httpContextAccessor?.HttpContext?.Request.Headers["X-Space-Id"].FirstOrDefault();
        if (string.IsNullOrEmpty(headerValue)) return false;
        return int.TryParse(headerValue, out spaceId);
    }

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task OnException(Exception ex, TContext context)
    {
        ExceptionDispatchInfo.Capture(ex).Throw();
        return Task.CompletedTask;
    }
}
