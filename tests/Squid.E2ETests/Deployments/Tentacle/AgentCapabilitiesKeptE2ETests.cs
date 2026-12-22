using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines;
using Squid.E2ETests.LiveEvents;
using Squid.Message.Models.Machines;
using Xunit;

namespace Squid.E2ETests.Deployments.Tentacle;

/// <summary>
/// Fidelity: HIGH. A real polling agent is health-checked by one server, and another one that never asked it fills its memory the way every
/// server does when it starts, over real Postgres and Redis (<see cref="LiveTaskE2EFixture{TTestClass}"/>). If it knows nothing about the
/// agent, look at <c>machine.runtime_capabilities_json</c>: NULL after a passed check means that something wrote an older machine over it.
/// </summary>
[Trait("Category", "E2E")]
public class AgentCapabilitiesKeptE2ETests : IClassFixture<LiveTaskE2EFixture<AgentCapabilitiesKeptE2ETests>>
{
    private readonly LiveTaskE2EFixture<AgentCapabilitiesKeptE2ETests> _fixture;

    public AgentCapabilitiesKeptE2ETests(LiveTaskE2EFixture<AgentCapabilitiesKeptE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task WhatAHealthCheckLearned_IsKnownToAServerThatStartsLater()
    {
        var other = _fixture.Services.GetRequiredService<ILifetimeScope>();
        var agent = 0;
        ManualHealthCheckResult check = null;
        await _fixture.Run<IRepository>(async repository => agent = await repository.QueryNoTracking<Machine>().Select(m => m.Id).SingleAsync());

        await _fixture.Run<IMachineHealthCheckService>(async service => check = await service.ManualHealthCheckAsync(agent));
        new MachineRuntimeCapabilitiesCacheHydrator(other).Start();

        check!.Successful.ShouldBeTrue(check.Detail);
        other.Resolve<IMachineRuntimeCapabilitiesCache>().TryGet(agent).SupportedServices.ShouldNotBeEmpty("a server that starts reads what the last health check stored");
    }
}
