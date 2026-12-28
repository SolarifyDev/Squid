using Mediator.Net.Pipeline;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Process;

namespace Squid.Core.Middlewares.ProcessContext;

public static class ProcessContextMiddleware
{
    public static void UseProcessContextValidation<TContext>(this IPipeConfigurator<TContext> configurator)
        where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IProcessContextGuard)} is registered properly.");

        configurator.AddPipeSpecification(new ProcessContextSpecification<TContext>(
            configurator.DependencyScope.Resolve<IProcessContextGuard>(),
            configurator.DependencyScope.Resolve<IRepository>()));
    }
}
