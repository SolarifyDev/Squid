using Mediator.Net.Pipeline;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Machines.Enrollment;

namespace Squid.Core.Middlewares.TargetEnrollment;

public static class TargetEnrollmentMiddleware
{
    public static void UseTargetEnrollment<TContext>(this IPipeConfigurator<TContext> configurator) where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
            throw new DependencyScopeNotConfiguredException($"IDependencyScope is not configured. Please ensure {nameof(IAgentCallContext)} and {nameof(ITargetEnrollmentGate)} are registered properly.");

        var callContext = configurator.DependencyScope.Resolve<IAgentCallContext>();
        var gate = configurator.DependencyScope.Resolve<ITargetEnrollmentGate>();

        configurator.AddPipeSpecification(new TargetEnrollmentSpecification<TContext>(callContext, gate));
    }
}
