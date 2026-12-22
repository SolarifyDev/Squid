using System.Net;
using System.Text;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Http;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>What every wire format shares: posting a JSON body and streaming the answer as events, with failures mapped to <see cref="ModelCallException"/> subtypes.</summary>
public sealed class ModelHttp(IModelHttpClientFactory httpClients) : IScopedDependency
{
    /// <summary>
    /// Posts <paramref name="json"/> and yields the answer's events. The only timeout is <see cref="ModelConnection.RequestTimeout"/> when one is set (a connection test); a run sets none, so an answer that stays silent
    /// for as long as it likes is never cut off. A peer that is really gone ends it as <see cref="ModelConnectionLostException"/>, found by the handler's keep-alive probes, not by a clock here.
    /// Only the status code and a short fixed reason ever leave this method: the response body is never read into a message or a log.
    /// </summary>
    public async IAsyncEnumerable<SseEvent> PostEventsAsync(ModelConnection connection, string url, IReadOnlyDictionary<string, string> headers, string json, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);

        if (connection.RequestTimeout is { } requestTimeout) timeout.CancelAfter(requestTimeout);

        using var client = httpClients.Create();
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
        // Version 2 where the server speaks it (HTTP/2 pings only run on HTTP/2; requests default to 1.1), 1.1 where it does not.
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json"), Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };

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
        catch (Exception ex) when (ex is HttpRequestException or System.IO.IOException)
        {
            throw new ModelConnectionLostException($"it broke while the answer was being read ({ex.GetType().Name})");
        }
    }

    private static bool IsTransportFailure(Exception ex, CancellationToken caller) => ex is HttpRequestException || ex is OperationCanceledException && !caller.IsCancellationRequested;

    private static ModelUnreachableException Unreachable(Exception ex, CancellationToken caller) => new(ex is OperationCanceledException ? "the request timed out" : DescribeTransportFailure(ex));

    private static string DescribeTransportFailure(Exception ex) => ex is HttpRequestException { InnerException: System.Security.Authentication.AuthenticationException } ? "the TLS handshake failed" : "the host did not answer (check the address and that it is reachable from the server)";

    /// <summary>Maps a non-success status to its typed exception. Public so a format's unit tests pin the mapping.</summary>
    public static void EnsureSuccess(HttpResponseMessage response) => EnsureSuccess((int)response.StatusCode, ModelRetryAdvice.Read(response));

    public static void EnsureSuccess(int status, ModelRetryAdvice advice = null)
    {
        if (status is >= 200 and < 300) return;

        var failure = FailureOf(status);

        failure.RetryAdvice = advice;

        throw failure;
    }

    private static ModelCallException FailureOf(int status) => status switch
    {
        >= 300 and < 400 => new ModelRedirectedException(status),
        401 or 403 => new ModelUnauthorizedException(status),
        404 => new ModelNotFoundException(),
        429 => new ModelRateLimitedException(),
        >= 500 => new ModelServerErrorException(status),
        _ => new ModelResponseInvalidException($"HTTP {status}", status)
    };
}
