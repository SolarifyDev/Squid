using System.Text.Json;

namespace Squid.CloudAuth.Azure;

/// <summary>
/// Microsoft Entra ID refused a sign-in (<c>{"error":"invalid_client","error_description":"AADSTS7000215: ..."}</c>):
/// <see cref="Code"/> is the AADSTS code (or <c>unknown</c>), <see cref="Description"/> Entra ID's own text.
/// </summary>
public sealed class AzureServiceException(string code, string description) : Exception(AzureErrors.FirstLine(description))
{
    public string Code { get; } = code;

    public string Description { get; } = description;

    /// <summary>What the code means for the operator, e.g. which credential to fix.</summary>
    public string Explanation => AzureErrors.Explain(Code, Description);

    public static AzureServiceException FromTokenResponse(string json)
    {
        try
        {
            var description = JsonDocument.Parse(json).RootElement.TryGetProperty("error_description", out var d) ? d.GetString() ?? string.Empty : json;
            var code = description.StartsWith("AADSTS", StringComparison.Ordinal) ? description.Split(':')[0] : "unknown";

            return new AzureServiceException(code, description);
        }
        catch (Exception malformed) when (malformed is JsonException or InvalidOperationException)
        {
            return new AzureServiceException("unknown", json);
        }
    }
}
