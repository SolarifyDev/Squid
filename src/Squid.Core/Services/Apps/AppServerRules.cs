using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Enums;
using Squid.Message.Json;

namespace Squid.Core.Services.Apps;

/// <summary>Which machines can run an app, and why not in words a person who knows nothing about targets understands. The list of servers and the publish use the same answer.</summary>
public static class AppServerRules
{
    /// <summary>A machine that runs containers of its own: a cluster or anything else that is no single server is not offered at all.</summary>
    public static bool IsServer(Machine machine) => TargetKinds.Of(machine.Endpoint) is { } kind && ContainerAppPlan.Declaration.TargetKinds.Contains(kind);

    /// <summary>Why an app cannot be published to this server now; null when it can. A server never checked yet is not refused: the publish finds out.</summary>
    public static string ProblemOf(Machine machine)
    {
        if (!IsServer(machine)) return "It is not a server apps can run on.";
        if (machine.IsDisabled) return "It is turned off in Squid.";
        if (machine.HealthStatus == MachineHealthStatus.Unavailable) return "Squid cannot reach it.";
        if (machine.HealthStatus == MachineHealthStatus.Unhealthy) return "It did not pass its last check.";
        if (IsWindows(machine)) return "It runs Windows, and apps need Linux with Docker.";
        if (DeploymentTargetFinder.ParseIds(machine.EnvironmentIds).Count == 0) return "It is not in an environment yet.";
        if (DeploymentTargetFinder.ParseRoles(machine.Roles).Count == 0) return "It has no target tag yet.";

        return null;
    }

    private static bool IsWindows(Machine machine)
    {
        if (string.IsNullOrWhiteSpace(machine.RuntimeCapabilitiesJson)) return false;

        try
        {
            return JsonSerializer.Deserialize<MachineRuntimeCapabilities>(machine.RuntimeCapabilitiesJson, SquidJsonDefaults.CaseInsensitive)?.Os?.Contains("windows", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
