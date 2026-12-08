using Microsoft.AspNetCore.Authentication.JwtBearer;
using Squid.Core.Services.Account.ApiKeys;

namespace Squid.Api.Authentication.ApiKey;

/// <summary>
/// An API key sent as <c>Authorization: Bearer API-…</c>, for clients that only offer a bearer-token field. Only a token in the current key format
/// counts, so a JWT never does. The header is parsed the way JwtBearer parses it, so both schemes agree on which of them owns a token.
/// </summary>
public static class BearerApiKey
{
    private const string BearerPrefix = "Bearer ";

    public static string From(HttpRequest request)
    {
        var authorization = request.Headers.Authorization.ToString();

        if (!authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)) return null;

        var token = authorization[BearerPrefix.Length..].Trim();

        return ApiKeyMaterial.IsCurrentFormat(token) ? token : null;
    }

    /// <summary>JwtBearer's message-received hook: an API key is left to the ApiKey scheme, so JWT validation neither fails, logs nor challenges with an error.</summary>
    public static Task LeaveApiKeysToTheApiKeyScheme(MessageReceivedContext context)
    {
        if (From(context.Request) != null) context.NoResult();

        return Task.CompletedTask;
    }
}
