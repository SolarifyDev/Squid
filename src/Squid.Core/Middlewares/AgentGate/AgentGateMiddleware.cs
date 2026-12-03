using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;

namespace Squid.Core.Middlewares.AgentGate;

public static class AgentGateMiddleware
{
    public static void UseAgentGate<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IAgentCallContext)} and {nameof(ICallerOriginAccessor)} are registered properly.");

        var callContext = configurator.DependencyScope.Resolve<IAgentCallContext>();
        var callerOrigin = configurator.DependencyScope.Resolve<ICallerOriginAccessor>();

        configurator.AddPipeSpecification(new AgentGateSpecification<TContext>(callContext, callerOrigin));
    }
}
