using System.Text;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Http;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>What every wire format shares: posting a JSON body and streaming the answer as events, with failures mapped to <see cref="ModelCallException"/> subtypes.</summary>
public sealed class ModelHttp(ISquidHttpClientFactory httpClientFactory) : IScopedDependency
{
    /// <summary>
    /// Posts <paramref name="json"/> and yields the answer's events. The connection's request timeout covers the whole answer, stream included.
    /// Only the status code and a short fixed reason ever leave this method: the response body is never read into a message or a log.
    /// </summary>
    public async IAsyncEnumerable<SseEvent> PostEventsAsync(ModelConnection connection, string url, IReadOnlyDictionary<string, string> headers, string json, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

        timeout.CancelAfter(connection.RequestTimeout);

        using var client = httpClientFactory.CreateClient(Timeout.InfiniteTimeSpan);
        using var response = await SendAsync(client, url, headers, json, timeout.Token, ct).ConfigureAwait(false);

        EnsureSuccess(response);

        await using var stream = await OpenStreamAsync(response, timeout.Token, ct).ConfigureAwait(false);

        await foreach (var sse in ReadEventsAsync(stream, timeout.Token, ct).ConfigureAwait(false))
            yield return sse;
    }

    public static string CombineUrl(string endpoint, string path) => $"{endpoint.TrimEnd('/')}/{path.TrimStart('/')}";

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string url, IReadOnlyDictionary<string, string> headers, string json, CancellationToken linked, CancellationToken caller)
    {
        using var request = BuildRequest(url, headers, json);

        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex, caller))
        {
            throw Unreachable(ex, caller);
        }
    }

    private static HttpRequestMessage BuildRequest(string url, IReadOnlyDictionary<string, string> headers, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        request.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value);

        return request;
    }

    private static async Task<Stream> OpenStreamAsync(HttpResponseMessage response, CancellationToken linked, CancellationToken caller)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(linked).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransportFailure(ex, caller))
        {
            throw Unreachable(ex, caller);
        }
    }

    private static async IAsyncEnumerable<SseEvent> ReadEventsAsync(Stream stream, CancellationToken linked, CancellationToken caller)
    {
        var enumerator = SseReader.ReadAsync(stream, linked).GetAsyncEnumerator(linked);

        try
        {
            while (await MoveNextAsync(enumerator, caller).ConfigureAwait(false))
                yield return enumerator.Current;
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> MoveNextAsync(IAsyncEnumerator<SseEvent> enumerator, CancellationToken caller)
    {
        try
        {
            return await enumerator.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested)
        {
            throw Unreachable(ex, caller);
        }
    }

    private static bool IsTransportFailure(Exception ex, CancellationToken caller) => ex is HttpRequestException || ex is OperationCanceledException && !caller.IsCancellationRequested;

    private static ModelUnreachableException Unreachable(Exception ex, CancellationToken caller) => new(ex is OperationCanceledException ? "the request timed out" : DescribeTransportFailure(ex));

    private static string DescribeTransportFailure(Exception ex) => ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } ? "the TLS handshake failed" : "the host did not answer (check the address and that it is reachable from the server)";

    /// <summary>Maps a non-success status to its typed exception. Public so a format's unit tests pin the mapping.</summary>
    public static void EnsureSuccess(HttpResponseMessage response) => EnsureSuccess((int)response.StatusCode);

    public static void EnsureSuccess(int status)
    {
        if (status is >= 200 and < 300) return;

        throw status switch
        {
            401 or 403 => new ModelUnauthorizedException(status),
            404 => new ModelNotFoundException(),
            429 => new ModelRateLimitedException(),
            >= 500 => new ModelServerErrorException(status),
            _ => new ModelResponseInvalidException($"HTTP {status}", status)
        };
    }
}
