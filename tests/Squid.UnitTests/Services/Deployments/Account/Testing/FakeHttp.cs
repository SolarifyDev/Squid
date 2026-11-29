using System.Net;
using System.Net.Http;
using Squid.Core.Services.Http;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

/// <summary>An HTTP handler that answers every request with a canned response and keeps what it was sent.</summary>
public sealed class FakeHttp : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

    public FakeHttp(HttpStatusCode status, string body, string mediaType = "text/xml") : this((_, _) => new HttpResponseMessage(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType) }) { }

    public FakeHttp(Func<HttpRequestMessage, string, HttpResponseMessage> respond) { _respond = respond; }

    public HttpRequestMessage Request { get; private set; }

    public string RequestBody { get; private set; }

    public ISquidHttpClientFactory Factory()
    {
        var factory = new Mock<ISquidHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(this, disposeHandler: false));

        return factory.Object;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Request = request;
        RequestBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        return _respond(request, RequestBody);
    }
}
