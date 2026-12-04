using Microsoft.AspNetCore.Http;
using Squid.Core.Settings.Server;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// Where a ticketed upload goes: <see cref="Path"/> and the ticket on Squid's own origin, the configured external URL when there is one, else the
/// origin the issuing request came in on (with a warning when that origin is plain HTTP and not loopback). The curl command streams the file as the
/// raw body, as the upload endpoint reads it.
/// </summary>
public sealed class PackageUploadUrls(IHttpContextAccessor httpContextAccessor, ServerUrlSetting serverUrl) : IScopedDependency
{
    /// <summary>The upload endpoint's path, followed by <c>/{ticket}</c>. Issued URLs point at it: changing it breaks every ticket in flight.</summary>
    public const string Path = "/api/v2/package-uploads";

    public const string Method = "POST";

    public const string FilePlaceholder = "<file>";

    public string For(string ticket) => $"{Origin()}{Path}/{ticket}";

    /// <summary>
    /// Streams the file (<c>-T</c>, never read into memory) as the raw body of a POST, and on a refusal prints the error envelope and exits non-zero
    /// (<c>--fail-with-body</c>, curl 7.76+; curl refuses it together with <c>-f</c>). The placeholder sits inside single quotes, so a path with
    /// spaces works as it is.
    /// </summary>
    public static string CurlFor(string uploadUrl) => $"curl -sS --fail-with-body -T '{FilePlaceholder}' -X {Method} -H 'Content-Type: application/octet-stream' '{uploadUrl}'";

    public const string PlainHttpWarning = "ServerUrl:ExternalUrl is not set and this request reached Squid over plain HTTP, so the upload URL uses it. If Squid sits behind a TLS proxy, ask the operator to set ServerUrl:ExternalUrl to the address clients use.";

    /// <summary>What the operator should fix when the URL may be wrong: no external URL configured and a plain-HTTP request from beyond loopback (likely a TLS proxy). Null otherwise.</summary>
    public string Warning() => string.IsNullOrWhiteSpace(serverUrl.ExternalUrl) && httpContextAccessor?.HttpContext?.Request is { IsHttps: false } request && !IsLoopback(request.Host.Host) ? PlainHttpWarning : null;

    private static bool IsLoopback(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));

    private string Origin() => string.IsNullOrWhiteSpace(serverUrl.ExternalUrl) ? RequestOrigin() : serverUrl.ExternalUrl.TrimEnd('/');

    private string RequestOrigin()
    {
        var request = httpContextAccessor?.HttpContext?.Request ?? throw new InvalidOperationException("An upload URL is issued from a request, or with ServerUrl:ExternalUrl configured");

        return $"{request.Scheme}://{request.Host}{request.PathBase}";
    }
}
