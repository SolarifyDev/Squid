using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans;

namespace Squid.Core.Middlewares.Idempotency;

public static class IdempotencyMiddleware
{
    public static void UseIdempotency<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IAgentCallContext)} and {nameof(IIdempotencyService)} are registered properly.");

        var callContext = configurator.DependencyScope.Resolve<IAgentCallContext>();
        var idempotency = configurator.DependencyScope.Resolve<IIdempotencyService>();
        var dryRun = configurator.DependencyScope.Resolve<IDryRunScope>();

        configurator.AddPipeSpecification(new IdempotencySpecification<TContext>(callContext, idempotency, dryRun));
    }
}
