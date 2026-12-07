using System.Linq.Expressions;
using System.Text.Json;
using Autofac;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Squid.Core.Constants;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Jobs;
using Squid.E2ETests.Deployments;
using Squid.E2ETests.ProjectTriggers;

namespace Squid.E2ETests.Infrastructure;

public class ProjectTriggerE2EFixture : DeploymentPipelineFixture<ProjectTriggerE2ETests>
{
    public List<Func<IDeploymentTaskExecutor, Task>> Deliveries { get; } = [];

    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);
        builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();

        var jobs = Substitute.For<ISquidBackgroundJobClient>();
        jobs.Enqueue(Arg.Any<Expression<Func<IDeploymentTaskExecutor, Task>>>(), HangfireConstants.DefaultQueue)
            .Returns(call =>
            {
                Deliveries.Add(call.Arg<Expression<Func<IDeploymentTaskExecutor, Task>>>().Compile());
                return $"test-job-{Deliveries.Count}";
            });
        builder.RegisterInstance(jobs).As<ISquidBackgroundJobClient>();
    }
}
