namespace Squid.Core.Services.Security.Exceptions;

/// <summary>
/// An edit moves the address a stored endpoint secret belongs to (<c>[SecretField(BoundTo = ...)]</c>) while keeping that secret (sent back masked,
/// or left out). Refused so the decrypted secret is never sent to an address it was not entered for; giving the secret again is accepted. HTTP 400.
/// </summary>
public sealed class EndpointSecretOriginChangedException : InvalidOperationException
{
    public EndpointSecretOriginChangedException(string secretField, IReadOnlyList<string> changedFields)
        : base($"'{string.Join("', '", changedFields)}' changed, so the stored '{secretField}' is not sent to the new address. Enter '{secretField}' again to keep using it there, or clear it.")
    {
        SecretField = secretField;
        ChangedFields = changedFields;
    }

    public string SecretField { get; }

    public IReadOnlyList<string> ChangedFields { get; }
}
