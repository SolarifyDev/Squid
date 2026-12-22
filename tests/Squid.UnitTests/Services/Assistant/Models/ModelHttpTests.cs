using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Http;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

public class ModelHttpTests
{
    private const string FakeKey = "test-key-not-real";
    private const string Body = "provider-body-must-not-leak";

    [Theory]
    [InlineData(401, typeof(ModelUnauthorizedException))]
    [InlineData(403, typeof(ModelUnauthorizedException))]
    [InlineData(404, typeof(ModelNotFoundException))]
    [InlineData(429, typeof(ModelRateLimitedException))]
    [InlineData(500, typeof(ModelServerErrorException))]
    [InlineData(503, typeof(ModelServerErrorException))]
    [InlineData(400, typeof(ModelResponseInvalidException))]
    [InlineData(302, typeof(ModelRedirectedException))]
    [InlineData(307, typeof(ModelRedirectedException))]
    [InlineData(301, typeof(ModelRedirectedException))]
    public async Task EveryFailureStatus_IsMappedToItsException_WithoutBodyOrKey(int status, Type expected)
    {
        var http = Http((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent($"{Body} {FakeKey}") }));

        var ex = await Should.ThrowAsync<ModelCallException>(() => Drain(http));

        ex.ShouldBeOfType(expected);
        ex.StatusCode.ShouldBe(status);
        ex.Message.ShouldNotContain(Body);
        ex.Message.ShouldNotContain(FakeKey);
    }

    [Fact]
    public async Task Success_StreamsTheEvents_AndSendsTheBodyAndHeaders()
    {
        HttpRequestMessage seen = null;
        string sentBody = null;
        var http = Http(async (request, _) =>
        {
            seen = request;
            sentBody = await request.Content.ReadAsStringAsync();

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: one\n\ndata: two\n\n", Encoding.UTF8, "text/event-stream") };
        });

        var events = await Drain(http, new Dictionary<string, string> { ["x-api-key"] = FakeKey });

        events.Select(e => e.Data).ShouldBe(["one", "two"]);
        seen.Method.ShouldBe(HttpMethod.Post);
        seen.RequestUri.ToString().ShouldBe("https://model.example/v1/x");
        seen.Headers.GetValues("x-api-key").ShouldBe([FakeKey]);
        sentBody.ShouldBe("{\"a\":1}");
    }

    [Fact]
    public async Task ConnectionFailure_IsUnreachable_NamingNothingButTheCause()
    {
        var http = Http((_, _) => throw new HttpRequestException("connect failed to host with key " + FakeKey));

        var ex = await Should.ThrowAsync<ModelUnreachableException>(() => Drain(http));

        ex.Message.ShouldNotContain(FakeKey);
    }

    [Fact]
    public async Task ASlowAnswer_TimesOutAsUnreachable()
    {
        var http = Http(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);

            return null;
        });

        var ex = await Should.ThrowAsync<ModelUnreachableException>(() => Drain(http, timeout: TimeSpan.FromMilliseconds(100)));

        ex.Message.ShouldContain("timed out");
    }

    [Fact]
    public async Task WithNoRequestTimeout_ASilentModelIsWaitedFor_NotCutOff()
    {
        var http = Http(async (_, ct) =>
        {
            await Task.Delay(1500, ct);

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: late\n\n", Encoding.UTF8, "text/event-stream") };
        });

        (await Drain(http, timeout: null)).Select(e => e.Data).ShouldBe(["late"]);
    }

    [Fact]
    public async Task TheRequest_AsksForHttp2_AndTakesHttp11IfTheServerHasNone_SoThePingsCanRun()
    {
        HttpRequestMessage seen = null;
        var http = Http((request, _) =>
        {
            seen = request;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: x\n\n") });
        });

        await Drain(http);

        seen.Version.ShouldBe(HttpVersion.Version20);
        seen.VersionPolicy.ShouldBe(HttpVersionPolicy.RequestVersionOrLower);
    }

    [Fact]
    public async Task ACallerCancellation_StaysACancellation()
    {
        using var cts = new CancellationTokenSource();
        var http = Http(async (_, ct) =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);

            return null;
        });

        await Should.ThrowAsync<OperationCanceledException>(() => Drain(http, ct: cts.Token));
    }

    [Fact]
    public async Task ABrokenStream_IsAConnectionLost()
    {
        var http = Http((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }));

        var ex = await Should.ThrowAsync<ModelConnectionLostException>(() => Drain(http));

        ex.Message.ShouldContain("connection to the model was lost");
    }

    private static ModelHttp Http(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        var factory = new Mock<IModelHttpClientFactory>();

        factory.Setup(f => f.Create()).Returns(() => new HttpClient(new StubHandler(respond)));

        return new ModelHttp(factory.Object);
    }

    private static async Task<List<SseEvent>> Drain(ModelHttp http, Dictionary<string, string> headers = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var connection = new ModelConnection("https://model.example/v1", FakeKey, "m", timeout);
        var events = new List<SseEvent>();

        await foreach (var sse in http.PostEventsAsync(connection, "https://model.example/v1/x", headers ?? new Dictionary<string, string>(), "{\"a\":1}", ct)) events.Add(sse);

        return events;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            return await respond(request, ct).ConfigureAwait(false);
        }
    }

    private sealed class BrokenStream : System.IO.Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new System.IO.IOException("broken pipe");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new System.IO.IOException("broken pipe");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new System.IO.IOException("broken pipe");
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
