using Mediator.Net.Pipeline;
using Squid.Core.Services.Secrets.Reveal;

namespace Squid.Core.Middlewares.PersonReveal;

public static class PersonRevealMiddleware
{
    public static void UsePersonReveal<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IPersonRevealService)} is registered properly.");

        configurator.AddPipeSpecification(new PersonRevealSpecification<TContext>(configurator.DependencyScope.Resolve<IPersonRevealService>()));
    }
}
