using Squid.Core.Services.Deployments.Variables;

namespace Squid.Core.Services.Security;

/// <summary>
/// Every mask Squid writes in place of a stored secret: a read of an endpoint, a step property or an AI agent's answer shows
/// <see cref="EndpointSecretFields.MaskedValue"/>, a read of a variable set <see cref="MaskedSensitiveValues.Mask"/>. Every save path takes any
/// of them as "keep the stored value", and an answer to an AI agent leaves one as it is, so a client that sends back what it read (a person's
/// page, an agent's plan) never overwrites a secret with a mask. One list, so a new mask cannot be written without every save knowing it.
/// </summary>
public static class SecretMasks
{
    public static IReadOnlyList<string> All { get; } = [EndpointSecretFields.MaskedValue, MaskedSensitiveValues.Mask];

    public static bool IsMask(string value) => value != null && All.Contains(value, StringComparer.Ordinal);
}
