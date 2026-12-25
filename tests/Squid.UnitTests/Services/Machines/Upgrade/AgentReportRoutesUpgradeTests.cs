using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Enums;
using Squid.Tentacle.Abstractions;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Core;
using Squid.Tentacle.Flavors.Tentacle;

namespace Squid.UnitTests.Services.Machines.Upgrade;

/// <summary>What the agent itself says about its system, read by the server that has to pick the upgrade for it. Both sides were right alone and did not fit.</summary>
public class AgentReportRoutesUpgradeTests
{
    [Fact]
    public void WhatTheAgentReports_FindsTheUpgradeForItsSystem()
    {
        var runtime = new TentacleFlavor().CreateRuntime(new TentacleFlavorContext { TentacleSettings = new TentacleSettings(), Configuration = new ConfigurationBuilder().Build() });
        var report = new CapabilitiesService(runtime.Metadata).GetCapabilities(new CapabilitiesRequest());
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();
        cache.Store(1, report.Metadata, report.AgentVersion, report.SupportedServices);

        var strategies = new IMachineUpgradeStrategy[] { new LinuxTentacleUpgradeStrategy(null, null), new WindowsTentacleUpgradeStrategy(null, null) };
        var picked = strategies.Where(s => s.CanHandle(nameof(CommunicationStyle.TentaclePolling), cache.TryGet(1))).Select(s => s.GetType());

        if (OperatingSystem.IsMacOS())
        {
            report.Metadata["os"].ShouldBe(AgentOperatingSystems.MacOS);
            picked.ShouldBeEmpty("neither the Linux nor the Windows upgrade runs on macOS");
        }
        else
        {
            picked.ShouldBe([OperatingSystem.IsWindows() ? typeof(WindowsTentacleUpgradeStrategy) : typeof(LinuxTentacleUpgradeStrategy)], $"the agent reported os '{report.Metadata["os"]}'");
        }
    }
}
