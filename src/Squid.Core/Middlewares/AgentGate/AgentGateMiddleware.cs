using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;

namespace Squid.Core.Middlewares.AgentGate;

public static class AgentGateMiddleware
{
    public static void UseAgentGate<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IAgentCallContext)} and {nameof(ICallerOriginAccessor)} and {nameof(IAgentRiskGate)} are registered properly.");

        var callContext = configurator.DependencyScope.Resolve<IAgentCallContext>();
        var callerOrigin = configurator.DependencyScope.Resolve<ICallerOriginAccessor>();
        var riskGate = configurator.DependencyScope.Resolve<IAgentRiskGate>();

        configurator.AddPipeSpecification(new AgentGateSpecification<TContext>(callContext, callerOrigin, riskGate));
    }
}
