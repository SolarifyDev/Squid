using System.Linq;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Enrollment.Installers;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Machines.Enrollment;

/// <summary>A ticket can be issued for a kind only when an installer builds its commands and a registration of that kind can present it.</summary>
public class TargetEnrollmentKindsTests
{
    private static readonly ITargetEnrollmentInstaller[] Installers = typeof(ITargetEnrollmentInstaller).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(ITargetEnrollmentInstaller).IsAssignableFrom(t)).Select(t => (ITargetEnrollmentInstaller)Activator.CreateInstance(t, Mock.Of<IMachineScriptService>())).ToArray();

    [Fact]
    public void TheEnrollableKinds_AreTheAgentsThatRegisterThemselves() => TargetEnrollmentKinds.All.ShouldBe([CommunicationStyle.TentaclePolling, CommunicationStyle.TentacleListening, CommunicationStyle.KubernetesAgent], ignoreOrder: true);

    [Fact]
    public void EveryEnrollableKind_HasExactlyOneInstaller_AndEveryInstallerKind_IsEnrollable()
    {
        var served = Installers.SelectMany(i => i.Kinds).ToList();

        served.ShouldBe(TargetEnrollmentKinds.All, ignoreOrder: true);
        served.Distinct().Count().ShouldBe(served.Count, "two installers serve one kind");
    }

    // An installer that gives the agent a subscription id must be for a registration that sends one back, or the binding could never hold.
    [Fact]
    public void AnInstallerGivingASubscriptionId_IsForARegistrationThatSendsOne()
    {
        var registrations = typeof(IEnrollableRegistration).Assembly.GetTypes().Where(t => t.IsClass && typeof(IEnrollableRegistration).IsAssignableFrom(t)).Select(t => (IEnrollableRegistration)Activator.CreateInstance(t)).ToList();

        foreach (var kind in Installers.Where(i => i.GivesSubscriptionId).SelectMany(i => i.Kinds))
            typeof(IEnrollableRegistration).Assembly.GetTypes().Single(t => t.IsClass && typeof(IEnrollableRegistration).IsAssignableFrom(t) && registrations.Any(r => r.GetType() == t && r.Style == kind)).GetProperty("SubscriptionId").ShouldNotBeNull($"{kind}'s registration sends no subscription id");
    }
}
