using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;

namespace Squid.E2ETests.LiveEvents;

/// <summary>A live stream held open over HTTP and read with the platform's own parser of server-sent events, so its bytes are judged by a client this product did not write.</summary>
public sealed class LiveHttpStream : IAsyncDisposable
{
    private readonly CancellationTokenSource _closing = new();
    private readonly HttpResponseMessage _answer;

    private LiveHttpStream(HttpResponseMessage answer, Task mayRead)
    {
        _answer = answer;

        Reader = LiveReader.Of(FramesAsync(mayRead));
    }

    public LiveReader Reader { get; }

    public HttpResponseHeaders Headers => _answer.Headers;

    /// <param name="mayRead">Until it completes, nothing more than the headers is taken from the connection.</param>
    public static async Task<LiveHttpStream> OpenAsync(HttpClient client, HttpRequestMessage request, Task mayRead = null)
    {
        var answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(30));

        answer.StatusCode.ShouldBe(HttpStatusCode.OK, answer.StatusCode == HttpStatusCode.OK ? null : await answer.Content.ReadAsStringAsync());
        answer.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        return new LiveHttpStream(answer, mayRead ?? Task.CompletedTask);
    }

    public static HttpRequestMessage Request(RoutingCaller caller, int taskId, string query = "", Credential credential = Credential.Jwt) => Request(caller, $"/api/v2/tasks/{taskId}/events{query}", credential);

    public static HttpRequestMessage Request(RoutingCaller caller, string path, Credential credential = Credential.Jwt)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (credential == Credential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", caller.Jwt);
        else request.Headers.Add("X-API-KEY", caller.ApiKey);

        request.Headers.Add("X-Space-Id", "1");

        return request;
    }

    private async IAsyncEnumerable<LiveFrame> FramesAsync(Task mayRead)
    {
        await mayRead;

        await using var body = await _answer.Content.ReadAsStreamAsync(_closing.Token);

        await foreach (var item in SseParser.Create(body).EnumerateAsync(_closing.Token)) yield return new LiveFrame(item.EventType, item.EventId == null ? null : long.Parse(item.EventId), JsonNode.Parse(item.Data)!.AsObject());
    }

    /// <summary>Drops the connection, as a person who closes the page or loses the network.</summary>
    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();

        _answer.Dispose();
    }
}
