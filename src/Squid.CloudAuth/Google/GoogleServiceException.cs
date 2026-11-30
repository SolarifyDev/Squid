using System.Text.Json;

namespace Squid.CloudAuth.Google;

/// <summary>
/// A Google token endpoint refused a sign-in (<c>{"error":"invalid_grant","error_description":"Invalid JWT Signature."}</c>):
/// <see cref="Error"/> is the OAuth error code (or <c>unknown</c>), <see cref="Description"/> Google's own text (or the body
/// when it is not a JSON object).
/// </summary>
public sealed class GoogleServiceException(string error, string description) : Exception($"{error}: {description}")
{
    public string Error { get; } = error;

    public string Description { get; } = description;

    public static GoogleServiceException FromTokenResponse(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;

            return root.ValueKind == JsonValueKind.Object ? new GoogleServiceException(Text(root, "error") ?? "unknown", Text(root, "error_description") ?? string.Empty) : new GoogleServiceException("unknown", json);
        }
        catch (JsonException)
        {
            return new GoogleServiceException("unknown", json);
        }
    }

    private static string Text(JsonElement root, string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
