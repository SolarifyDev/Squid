using System.Linq;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Validation;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.UnitTests.Services.Deployments.Execution.Validation;

/// <summary>
/// Agents on Linux and macOS up to 1.9.15 said nothing about their shells and roles. One that starts to say them, when it is upgraded or newly checked, must never lose a step it could run before.
/// </summary>
public class ReportedShellsAndRolesTests
{
    private static readonly List<IReadOnlyDictionary<string, IReadOnlySet<string>>> Requirements = typeof(IActionHandler).Assembly.GetTypes()
        .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(IActionHandler).IsAssignableFrom(type) && type.GetProperty(nameof(IActionHandler.StaticRequirements)) != null)
        .Select(RequirementsOf).ToList();

    [Theory]
    [InlineData("Linux", "bash,sh", "systemd")]
    [InlineData("Linux", "pwsh,bash,sh", "systemd,docker,nginx")]
    [InlineData("Linux", "sh", "")]
    [InlineData("macOS", "bash,sh", "")]
    [InlineData("Unix 5.10.0.30", "bash,sh", "systemd")]
    [InlineData("Unknown", "bash,sh", "")]
    [InlineData("", "bash,sh", "")]
    public void AnAgentThatSaysWhatItHas_IsRefusedNothingItWasAllowed(string os, string shells, string roles)
    {
        foreach (var requirements in Requirements)
        {
            var silent = RefusedSlots(requirements, new MachineRuntimeCapabilities { Os = os, Architecture = "X64" });
            var telling = RefusedSlots(requirements, new MachineRuntimeCapabilities { Os = os, Architecture = "X64", InstalledShells = shells, InstalledRoles = roles });

            telling.ShouldBeSubsetOf(silent);
        }
    }

    [Fact]
    public void TheStepsThatAskForSomething_AreFound() => Requirements.Count(r => r.Count > 0).ShouldBeGreaterThanOrEqualTo(4);

    // What a step asks for does not depend on the services it is built with.
    private static IReadOnlyDictionary<string, IReadOnlySet<string>> RequirementsOf(Type handler)
    {
        var constructor = handler.GetConstructors().First();

        return ((IActionHandler)constructor.Invoke(new object[constructor.GetParameters().Length])).StaticRequirements;
    }

    private static List<string> RefusedSlots(IReadOnlyDictionary<string, IReadOnlySet<string>> requirements, MachineRuntimeCapabilities agent)
        => new CapabilityValidator().ValidateStaticRequirements(requirements, MachineCapabilitySet.From(agent), new RunScriptIntent { Name = "run-script", ScriptBody = "echo" }, CommunicationStyle.TentaclePolling).Select(v => v.Detail).ToList();
}
