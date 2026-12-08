using Autofac;
using Microsoft.Extensions.Configuration;
using Squid.E2ETests.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Transport;

namespace Squid.E2ETests.Deployments;

public class DeploymentPipelineFixture<TTestClass> : E2EFixtureBase<TTestClass>
{
    public CapturingExecutionStrategy ExecutionCapture { get; } = new();

    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        builder.Register(ctx =>
            new CapturingTransportRegistry(
                ctx.Resolve<IEnumerable<IDeploymentTransport>>(),
                ExecutionCapture))
            .As<ITransportRegistry>()
            .InstancePerLifetimeScope();
    }
}
