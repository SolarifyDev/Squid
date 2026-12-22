using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;

namespace Squid.Core.Services.DeploymentExecution.Transport;

/// <summary>
/// The step catalog's kind of a deployment target, from the communication style its endpoint names. The two enums share their names (a guard test keeps every
/// style that is a real transport mapped), so a new transport is a new kind without a table to edit here.
/// </summary>
public static class TargetKinds
{
    /// <summary>The kind of a target with this endpoint; null for an endpoint whose style is unknown or none.</summary>
    public static ActionTargetKind? Of(string endpointJson) => Of(CommunicationStyleParser.Parse(endpointJson));

    public static ActionTargetKind? Of(CommunicationStyle style) => Enum.TryParse<ActionTargetKind>(style.ToString(), ignoreCase: false, out var kind) && Enum.IsDefined(kind) && kind != ActionTargetKind.Server ? kind : null;
}
