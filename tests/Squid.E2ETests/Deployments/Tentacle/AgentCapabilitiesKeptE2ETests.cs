using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Upgrade;
using Squid.E2ETests.LiveEvents;
using Squid.Message.Enums;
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
        other.Resolve<IMachineRuntimeCapabilitiesCache>().TryGet(agent).InstalledShells.ShouldNotBeEmpty("the agent looks for the shells of its own host");
        check.Detail.ShouldNotContain("shell=unknown");
    }

    // An upgrade is followed by asking every 3 seconds: answered from the cache of a minute ago, its log would stand still.
    [Fact]
    public async Task ACheckSomebodyAskedFor_AsksTheAgentEachTime_AndAnOrdinaryOneIsAnsweredFromTheCache()
    {
        Machine agent = null;
        await _fixture.Run<IRepository>(async repository => agent = await repository.QueryNoTracking<Machine>().SingleAsync());

        var before = _fixture.Agent.CapabilitiesCalls;
        for (var i = 0; i < 3; i++) await _fixture.Run<IMachineHealthCheckService>(service => service.ManualHealthCheckAsync(agent.Id));
        var asked = _fixture.Agent.CapabilitiesCalls - before;

        for (var i = 0; i < 3; i++) await _fixture.Run<TentacleHealthCheckStrategy>(async strategy => (await strategy.CheckHealthAsync(agent, null, CancellationToken.None)).Healthy.ShouldBeTrue());
        var ordinary = _fixture.Agent.CapabilitiesCalls - before - asked;

        asked.ShouldBe(3);
        ordinary.ShouldBeLessThanOrEqualTo(1, "three checks within a minute reach the agent once at most");
    }

    // The agent describes its own system: when the server could not read that, no Linux agent could be upgraded from the page.
    [Fact]
    public async Task ACheckedAgent_HasExactlyOneUpgradeStrategyOnSupportedSystems()
    {
        var agent = 0;
        MachineRuntimeCapabilities known = null;
        await _fixture.Run<IRepository>(async repository => agent = await repository.QueryNoTracking<Machine>().Select(m => m.Id).SingleAsync());

        await _fixture.Run<IMachineHealthCheckService>(service => service.ManualHealthCheckAsync(agent));
        await _fixture.Run<IMachineRuntimeCapabilitiesCache>(cache => { known = cache.TryGet(agent); return Task.CompletedTask; });

        await _fixture.Run<IEnumerable<IMachineUpgradeStrategy>>(strategies =>
        {
            known.IsMacOS.ShouldBe(OperatingSystem.IsMacOS());
            strategies.Count(strategy => strategy.CanHandle(nameof(CommunicationStyle.TentaclePolling), known)).ShouldBe(OperatingSystem.IsMacOS() ? 0 : 1, $"the agent reported os '{known.Os}'");

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TwoLooksAtAnUpgrade_SecondsApart_EachSaveWhatTheAgentSaysThen()
    {
        var agent = 0;
        await _fixture.Run<IRepository>(async repository => agent = await repository.QueryNoTracking<Machine>().Select(m => m.Id).SingleAsync());

        (await LookAsync("Downloading")).ShouldBe(("IN_PROGRESS", "Downloading"));
        (await LookAsync("Downloading\nRestarting")).ShouldBe(("IN_PROGRESS", "Downloading\nRestarting"));

        async Task<(string Status, string Log)> LookAsync(string log)
        {
            _fixture.Agent.ReportUpgrade("""{"schemaVersion":2,"status":"IN_PROGRESS"}""", """{"phase":"A","kind":"start","msg":"Upgrade started"}""", log);

            await _fixture.Run<IUpgradeProgressPoller>(poller => poller.PollAsync(new UpgradeProgressPoll { MachineId = agent }, CancellationToken.None));

            var trace = await _fixture.Run<IUpgradeTracePersistence, SavedUpgradeTrace>(traces => traces.LoadAsync(agent, null, CancellationToken.None));

            return (trace?.Snapshot.Status?.Status, trace?.Snapshot.Log);
        }
    }
}
