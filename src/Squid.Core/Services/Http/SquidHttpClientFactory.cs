using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.Deployments.ExternalFeeds;

namespace Squid.Core.Services.Http;

/// <summary>
/// Dedicated HTTP clients for external package feeds and container registries: automatic redirects are disabled so redirect hops can be
/// validated individually without leaking credentials across origins, and DNS answers are validated before connecting.
/// </summary>
public static class ExternalFeedHttpClient
{
    public const string Name = "external-feed";
    public const string PublicOnlyName = "external-feed-public";
    internal const int MaxRedirects = 5;

    public static SocketsHttpHandler CreateHandler(bool publicOnly = false) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = (context, ct) => ConnectAsync(context, publicOnly, ct)
    };

    /// <summary>
    /// Issues a GET request and follows up to <see cref="MaxRedirects"/> redirects hop-by-hop, re-validating every hop's scheme, host,
    /// and address policy, and never forwarding <c>Authorization</c> headers across origins.
    /// </summary>
    internal static async Task<HttpResponseMessage> GetFollowingRedirectsAsync(
        ISquidHttpClientFactory httpClientFactory,
        Uri initialUri,
        TimeSpan timeout,
        Dictionary<string, string> headers,
        bool publicOnly,
        CancellationToken ct,
        Uri credentialOrigin = null)
    {
        var authOrigin = credentialOrigin ?? initialUri;
        var currentUri = initialUri;
        var currentPublicOnly = publicOnly || !DockerRegistryAuthHelper.IsSameOrigin(authOrigin, currentUri);

        for (var hop = 0; ; hop++)
        {
            var sameAuthOrigin = DockerRegistryAuthHelper.IsSameOrigin(authOrigin, currentUri);
            var hopHeaders = sameAuthOrigin ? headers : StripAuthorization(headers);
            var client = CreateClient(httpClientFactory, timeout, headers: null, currentPublicOnly);

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);

            if (hopHeaders != null)
            {
                foreach (var (key, value) in hopHeaders)
                    request.Headers.TryAddWithoutValidation(key, value);
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (!IsRedirect(response.StatusCode) || response.Headers.Location == null || hop >= MaxRedirects)
                return response;

            var location = response.Headers.Location;
            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);

            if (!IsAllowedRedirectTarget(authOrigin, currentUri, nextUri, publicOnly))
                return response;

            response.Dispose();
            currentUri = nextUri;
            currentPublicOnly = publicOnly || !IsSameHost(authOrigin, nextUri);
        }
    }

    internal static bool IsAllowedRedirectTarget(Uri initialUri, Uri currentUri, Uri nextUri, bool publicOnly)
    {
        if (nextUri == null || !nextUri.IsAbsoluteUri || !string.IsNullOrEmpty(nextUri.UserInfo))
            return false;

        if (!nextUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !nextUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        if (currentUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && nextUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return false;

        var host = NormalizeHost(nextUri.DnsSafeHost);
        if (string.IsNullOrWhiteSpace(host))
            return false;

        var requirePublic = publicOnly || !IsSameHost(initialUri, nextUri);

        if (requirePublic)
        {
            if (IsLocalhostName(host))
                return false;

            return !IPAddress.TryParse(host, out var publicCandidate) || RestrictedAddresses.IsPublic(publicCandidate);
        }

        return !IPAddress.TryParse(host, out var candidate) || !RestrictedAddresses.IsRestricted(candidate);
    }

    private static HttpClient CreateClient(
        ISquidHttpClientFactory httpClientFactory, TimeSpan timeout, Dictionary<string, string> headers, bool publicOnly) =>
        httpClientFactory is IExternalFeedHttpClientFactory safe
            ? safe.CreateExternalFeedClient(timeout: timeout, headers: headers, publicOnly: publicOnly)
            : httpClientFactory.CreateClient(timeout: timeout, headers: headers);

    private static Dictionary<string, string> StripAuthorization(Dictionary<string, string> headers)
    {
        if (headers == null || headers.Count == 0)
            return null;

        Dictionary<string, string> filtered = null;

        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase))
                continue;

            filtered ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            filtered[key] = value;
        }

        return filtered;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;

    private static bool IsSameHost(Uri left, Uri right) =>
        left != null && right != null
        && string.Equals(NormalizeHost(left.DnsSafeHost), NormalizeHost(right.DnsSafeHost), StringComparison.OrdinalIgnoreCase);

    private static bool IsLocalhostName(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeHost(string host) =>
        host?.Trim().Trim('[', ']').TrimEnd('.');

    private static bool IsProxyConnection(DnsEndPoint endPoint, Uri targetUri)
    {
        if (targetUri == null)
            return false;

        var endPointHost = NormalizeHost(endPoint.Host);
        var targetHost = NormalizeHost(targetUri.DnsSafeHost);

        return !string.Equals(endPointHost, targetHost, StringComparison.OrdinalIgnoreCase)
            || endPoint.Port != targetUri.Port;
    }

    private static void ValidateProxiedTarget(Uri targetUri, bool publicOnly)
    {
        var host = NormalizeHost(targetUri.DnsSafeHost);

        if (publicOnly && IsLocalhostName(host))
            throw new HttpRequestException($"Blocked connection to restricted address for host '{host}'.");

        if (!IPAddress.TryParse(host, out var literal))
            return;

        var allowed = publicOnly
            ? RestrictedAddresses.IsPublic(literal)
            : !RestrictedAddresses.IsRestricted(literal);

        if (!allowed)
            throw new HttpRequestException($"Blocked connection to restricted address for host '{host}'.");
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, bool publicOnly, CancellationToken ct)
    {
        var endPoint = context.DnsEndPoint;
        var targetUri = context.InitialRequestMessage?.RequestUri;

        if (IsProxyConnection(endPoint, targetUri))
        {
            ValidateProxiedTarget(targetUri, publicOnly);
            var proxyAddresses = IPAddress.TryParse(NormalizeHost(endPoint.Host), out var proxyLiteral)
                ? [proxyLiteral]
                : await Dns.GetHostAddressesAsync(endPoint.Host, ct).ConfigureAwait(false);
            return await ConnectToAddressesAsync(proxyAddresses, endPoint, ct).ConfigureAwait(false);
        }

        var addresses = IPAddress.TryParse(NormalizeHost(endPoint.Host), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endPoint.Host, ct).ConfigureAwait(false);

        var allowed = addresses.Where(address => publicOnly
            ? RestrictedAddresses.IsPublic(address)
            : !RestrictedAddresses.IsRestricted(address)).ToArray();

        if (allowed.Length == 0)
            throw new HttpRequestException($"Blocked connection to restricted address for host '{endPoint.Host}'.");

        return await ConnectToAddressesAsync(allowed, endPoint, ct).ConfigureAwait(false);
    }

    private static async ValueTask<Stream> ConnectToAddressesAsync(IPAddress[] addresses, DnsEndPoint endPoint, CancellationToken ct)
    {
        Exception lastError = null;

        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), ct).ConfigureAwait(false);

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastError ?? new HttpRequestException($"Failed to connect to host '{endPoint.Host}'.");
    }
}

public interface IExternalFeedHttpClientFactory
{
    HttpClient CreateExternalFeedClient(TimeSpan? timeout = null, Dictionary<string, string> headers = null, bool publicOnly = false);
}

public interface ISquidHttpClientFactory : IScopedDependency
{
    Task<T> GetAsync<T>(string requestUrl, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false);

    Task<T> PostAsync<T>(string requestUrl, HttpContent content, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false);
    
    Task<T> PutAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false,
        Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default);

    Task<T> DeleteAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false,
        Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default);
    
    Task<T> PostAsJsonAsync<T>(string requestUrl, object value, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false);
    
    Task<HttpResponseMessage> PostAsJsonAsync(string requestUrl, object value, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true);

    Task<T> PostAsStreamAsync<T>(string requestUrl, object value, CancellationToken cancellationToken,
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false);

    Task<T> PostAsMultipartAsync<T>(string requestUrl, Dictionary<string, string> formData, Dictionary<string, (byte[], string)> fileData,
        CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false);

    HttpClient CreateClient(TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null);
}

public class SquidHttpClientFactory : ISquidHttpClientFactory, IExternalFeedHttpClientFactory
{
    private readonly ILifetimeScope _scope;

    public SquidHttpClientFactory(ILifetimeScope scope)
    {
        _scope = scope;
    }

    public HttpClient CreateExternalFeedClient(TimeSpan? timeout = null, Dictionary<string, string> headers = null, bool publicOnly = false)
    {
        var name = publicOnly ? ExternalFeedHttpClient.PublicOnlyName : ExternalFeedHttpClient.Name;
        var client = _scope.TryResolve(out IHttpClientFactory httpClientFactory)
            ? httpClientFactory.CreateClient(name)
            : new HttpClient(ExternalFeedHttpClient.CreateHandler(publicOnly), disposeHandler: true);

        if (timeout != null)
            client.Timeout = timeout.Value;

        if (headers != null)
        {
            foreach (var header in headers)
                client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        return client;
    }

    public HttpClient CreateClient(TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null)
    {
        var scope = beginScope ? _scope.BeginLifetimeScope() : _scope;
        
        var canResolve = scope.TryResolve(out IHttpClientFactory httpClientFactory);
        
        var client = canResolve ? httpClientFactory.CreateClient() : new HttpClient();
        
        if (timeout != null)
            client.Timeout = timeout.Value;

        if (headers == null) return client;
        
        foreach (var header in headers)
        {
            client.DefaultRequestHeaders.Add(header.Key, header.Value);
        }

        return client;
    }

    public async Task<T> GetAsync<T>(string requestUrl, CancellationToken cancellationToken,
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .GetAsync(requestUrl, cancellationToken).ConfigureAwait(false);
            
            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Get, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
            
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }

    public async Task<T> PostAsync<T>(string requestUrl, HttpContent content, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .PostAsync(requestUrl, content, cancellationToken).ConfigureAwait(false);

            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Post, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
            
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }

    public async Task<T> PutAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false,
        Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .PutAsync(requestUrl, content, cancellationToken).ConfigureAwait(false);

            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Put, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }
    
    public async Task<T> DeleteAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false,
        Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .DeleteAsync(requestUrl, cancellationToken).ConfigureAwait(false);

            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Delete, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }

    public async Task<T> PostAsJsonAsync<T>(string requestUrl, object value, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .PostAsJsonAsync(requestUrl, value, cancellationToken).ConfigureAwait(false);
            
            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Post, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
            
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }
    
    public async Task<HttpResponseMessage> PostAsJsonAsync(string requestUrl, object value, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
            await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .PostAsJsonAsync(requestUrl, value, cancellationToken).ConfigureAwait(false), cancellationToken, shouldLogError).ConfigureAwait(false);
    }
    
    public async Task<T> PostAsStreamAsync<T>(string requestUrl, object value, CancellationToken cancellationToken, 
        TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var jsonContent = JsonSerializer.Serialize(value, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

            var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
            {
                Content = new StringContent(jsonContent, Encoding.UTF8, "application/json")
            };
            
            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            
            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Post, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);
            
        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }
    
    public async Task<T> PostAsMultipartAsync<T>(string requestUrl, Dictionary<string, string> formData, Dictionary<string, (byte[], string)> fileData,
        CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false)
    {
        return await SafelyProcessRequestAsync(requestUrl, async () =>
        {
            var multipartContent = new MultipartFormDataContent();

            foreach (var data in formData)
            {
                multipartContent.Add(new StringContent(data.Value), data.Key);
            }

            foreach (var file in fileData)
            {
                multipartContent.Add(new ByteArrayContent(file.Value.Item1), file.Key, file.Value.Item2);
            }

            var request = new HttpRequestMessage(HttpMethod.Post, requestUrl)
            {
                Content = multipartContent
            };

            var response = await CreateClient(timeout: timeout, beginScope: beginScope, headers: headers)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            return await ReadAndLogResponseAsync<T>(requestUrl, HttpMethod.Post, response, cancellationToken, isNeedToReadErrorContent).ConfigureAwait(false);

        }, cancellationToken, shouldLogError).ConfigureAwait(false);
    }
    
    private static async Task<T> ReadAndLogResponseAsync<T>(string requestUrl, HttpMethod httpMethod,
        HttpResponseMessage response, CancellationToken cancellationToken, bool isNeedToReadErrorContent = false)
    {
        // Read body as string once — stream can only be consumed once
        var bodyString = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode && !isNeedToReadErrorContent)
        {
            LogHttpError(requestUrl, httpMethod, response, bodyString);
            return default;
        }

        try
        {
            return DeserializeBody<T>(bodyString);
        }
        catch
        {
            LogHttpError(requestUrl, httpMethod, response, bodyString);
            return default;
        }
    }

    private static T DeserializeBody<T>(string bodyString)
    {
        if (typeof(T) == typeof(string))
            return (T)(object)bodyString;

        if (typeof(T) == typeof(byte[]))
            return (T)(object)Encoding.UTF8.GetBytes(bodyString);

        return JsonSerializer.Deserialize<T>(bodyString);
    }

    private static void LogHttpError(string requestUrl, HttpMethod httpMethod, HttpResponseMessage response, string bodyString)
    {
        Log.Error("Squid http {Method} {Url} error, Status: {StatusCode}, As string: {ResponseAsString}",
            httpMethod.ToString(), requestUrl, (int)response.StatusCode, bodyString);
    }
    
    private static async Task<T> SafelyProcessRequestAsync<T>(string requestUrl, Func<Task<T>> func, CancellationToken cancellationToken, bool shouldLogError = true)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            return await func().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Log.Warning(ex, "Request timed out for {RequestUrl}", requestUrl);
            return default;
        }
        catch (Exception ex)
        {
            if (shouldLogError)
                Log.Error(ex, "Error on requesting {RequestUrl}", requestUrl);
            else
                Log.Warning(ex, "Error on requesting {RequestUrl}", requestUrl);

            return default;
        }
    }
}