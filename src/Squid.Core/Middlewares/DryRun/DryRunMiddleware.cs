using Mediator.Net.Pipeline;
using Squid.Core.Services.Plans;

namespace Squid.Core.Middlewares.DryRun;

public static class DryRunMiddleware
{
    public static void UseDryRun<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IDryRunScope)} is registered properly.");

        configurator.AddPipeSpecification(new DryRunSpecification<TContext>(configurator.DependencyScope.Resolve<IDryRunScope>()));
    }
}
