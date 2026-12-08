using Microsoft.AspNetCore.Http;
using Squid.Core.Settings.Server;
using Squid.Message.Constants;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// Where a ticketed upload goes: <see cref="Path"/> and the ticket on Squid's own origin, the configured external URL when there is one, else the
/// origin the issuing request came in on (with a warning when that origin is plain HTTP and not loopback). The curl command streams the file as the
/// raw body, as the upload endpoint reads it. The page link a person opens (<see cref="PackageUploadPages"/>) takes the request's origin only for a
/// request from this very machine: elsewhere the Host header is the client's word, and a link a person trusts must not be built from it.
/// </summary>
public sealed class PackageUploadUrls(IHttpContextAccessor httpContextAccessor, ServerUrlSetting serverUrl) : IScopedDependency
{
    /// <summary>The upload endpoint's path, followed by <c>/{ticket}</c>. Issued URLs point at it: changing it breaks every ticket in flight.</summary>
    public const string Path = "/api/v2/package-uploads";

    public const string Method = "POST";

    public const string FilePlaceholder = "<file>";

    public string For(string ticket) => $"{Origin()}{Path}/{ticket}";

    /// <summary>The upload page for <paramref name="ticket"/>: absolute under the external URL or, for a request from this machine, its origin; else only the path.</summary>
    public string PageFor(string ticket) => $"{PageOrigin()}{PackageUploadPages.PagePath(ticket)}";

    /// <summary>
    /// Streams the file (<c>-T</c>, never read into memory) as the raw body of a POST, and on a refusal prints the error envelope and exits non-zero
    /// (<c>--fail-with-body</c>, curl 7.76+; curl refuses it together with <c>-f</c>). The placeholder sits inside single quotes, so a path with
    /// spaces works as it is.
    /// </summary>
    public static string CurlFor(string uploadUrl) => $"curl -sS --fail-with-body -T '{FilePlaceholder}' -X {Method} -H 'Content-Type: application/octet-stream' '{uploadUrl}'";

    public const string PlainHttpWarning = "ServerUrl:ExternalUrl is not set and this request reached Squid over plain HTTP, so the upload URL uses it. If Squid sits behind a TLS proxy, ask the operator to set ServerUrl:ExternalUrl to the address clients use.";

    public const string PagePathOnlyWarning = "ServerUrl:ExternalUrl is not set and this request did not come from Squid's own machine, so pageUrl is only the page's path: the person opens it on Squid in their browser. Ask the operator to set ServerUrl:ExternalUrl to the address clients use.";

    /// <summary>
    /// What the operator should fix when a URL may be wrong: no external URL configured and a plain-HTTP request from beyond loopback (likely a TLS
    /// proxy), or a request from another machine (the page link is only a path). Null otherwise.
    /// </summary>
    public string Warning()
    {
        var warnings = new[] { IsPlainHttpFromBeyondLoopback() ? PlainHttpWarning : null, IsPageOnlyAPath() ? PagePathOnlyWarning : null }.Where(w => w != null).ToList();

        return warnings.Count == 0 ? null : string.Join(" ", warnings);
    }

    private bool IsPlainHttpFromBeyondLoopback() => !HasExternalUrl() && httpContextAccessor?.HttpContext?.Request is { IsHttps: false } request && !IsLoopback(request.Host.Host);

    private bool IsPageOnlyAPath() => !HasExternalUrl() && !IsFromThisMachine();

    private bool HasExternalUrl() => !string.IsNullOrWhiteSpace(serverUrl.ExternalUrl);

    private bool IsFromThisMachine() => httpContextAccessor?.HttpContext?.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address);

    private static bool IsLoopback(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));

    private string Origin() => HasExternalUrl() ? serverUrl.ExternalUrl.TrimEnd('/') : RequestOrigin();

    private string PageOrigin() => HasExternalUrl() || IsFromThisMachine() ? Origin() : string.Empty;

    private string RequestOrigin()
    {
        var request = httpContextAccessor?.HttpContext?.Request ?? throw new InvalidOperationException("An upload URL is issued from a request, or with ServerUrl:ExternalUrl configured");

        return $"{request.Scheme}://{request.Host}{request.PathBase}";
    }
}
