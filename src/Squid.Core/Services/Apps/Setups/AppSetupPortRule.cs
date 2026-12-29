using System.Globalization;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>From what a failed publish reported to the port the app should be asked on. What a script reports is input: only a port, and only when there is no other it could be.</summary>
public static class AppSetupPortRule
{
    /// <summary>Null when the failure was another one, when the app can be reached on more than one port, or when the servers that reported do not all say the same, the port it was asked on included.</summary>
    public static int? PortToUse(IReadOnlyList<PublishOutcome> outcomes)
    {
        if (outcomes.Count == 0 || outcomes.Any(o => o.FailureCode != PublishFailureCodes.PortMismatch || !o.IsOnlyPort || o.FailureDetail != outcomes[0].FailureDetail || o.AskedPort != outcomes[0].AskedPort)) return null;

        return Port(outcomes[0].FailureDetail);
    }

    /// <summary>Whether every server the deployment went to is among those that reported. A deployment that names no servers went to whichever had the role, and which those were is not kept: false.</summary>
    public static bool AllReported(IReadOnlyList<PublishOutcome> outcomes, IReadOnlySet<int> servers) => servers.Count > 0 && servers.SetEquals(outcomes.Select(o => o.MachineId));

    public static int? Port(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535 ? port : null;
}
