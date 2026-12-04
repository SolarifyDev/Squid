using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

public static class ActionTypeSpecExtensions
{
    /// <summary>
    /// The keys of the spec's secret properties, compared case-insensitively as <c>GetProperty</c> and the import mappers do (some readers,
    /// such as the Manual handler and <c>GetNamespaceFromAction</c>, compare names exactly, so always write keys as declared).
    /// </summary>
    public static IReadOnlySet<string> SecretKeys(this ActionTypeSpec spec) => spec.Properties.Where(p => p.Secret).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
