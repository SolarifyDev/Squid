using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Http;

namespace Squid.UnitTests.Services.Deployments.ExternalFeeds;

public class ExternalFeedHttpClientTests
{
    // Real SocketsHttpHandler + ConnectCallback over a local loopback HTTP proxy (HTTPS CONNECT tunnel).
    // Even under publicOnly: true, the loopback proxy address must NOT be blocked when tunneling to a public host.
    [Fact]
    public async Task PublicOnlyHandler_ThroughLoopbackHttpsProxy_ConnectsToProxyForPublicTarget_AndBlocksRestrictedTargets()
    {
        using var proxyListener = new TcpListener(IPAddress.Loopback, 0);
        proxyListener.Start();
        var proxyPort = ((IPEndPoint)proxyListener.LocalEndpoint).Port;

        using var handler = ExternalFeedHttpClient.CreateHandler(publicOnly: true);
        handler.UseProxy = true;
        handler.Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}");
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var receivedConnectLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptTask = Task.Run(async () =>
        {
            using var tcp = await proxyListener.AcceptTcpClientAsync();
            await using var stream = tcp.GetStream();
            var buffer = new byte[1024];
            var read = await stream.ReadAsync(buffer);
            var firstLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
            receivedConnectLine.TrySetResult(firstLine);
            await stream.WriteAsync("HTTP/1.1 502 Proxy Test Stop\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        });

        // Public target: must reach ConnectCallback, recognise CONNECT as a proxy, and connect to 127.0.0.1:{proxyPort}.
        var publicEx = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetAsync("https://registry-1.docker.io/v2/library/hello-world/tags/list"));
        publicEx.Message.ShouldNotContain("Blocked connection to restricted address");
        (await receivedConnectLine.Task.WaitAsync(TimeSpan.FromSeconds(5)))
            .ShouldStartWith("CONNECT registry-1.docker.io:443");
        await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Restricted targets over the SAME proxy must still be blocked before connecting to the proxy.
        var metadataEx = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetAsync("https://169.254.169.254/latest/meta-data"));
        metadataEx.Message.ShouldContain("Blocked connection to restricted address");

        var privateEx = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetAsync("https://10.0.0.5/secret"));
        privateEx.Message.ShouldContain("Blocked connection to restricted address");
    }

    // Real SocketsHttpHandler + ConnectCallback with an internationalised domain name (IDN).
    // Comparing punycode endPoint.Host with Unicode DnsSafeHost previously misclassified direct IDN requests as proxied.
    [Fact]
    public async Task PublicOnlyHandler_DirectIdnHostResolvingToPrivateAddress_IsBlocked()
    {
        using var handler = ExternalFeedHttpClient.CreateHandler(
            publicOnly: true,
            resolveDns: (host, _) =>
            {
                host.ShouldBe("xn--tda.example.com");
                return Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.5")]);
            });
        handler.UseProxy = false;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var ex = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetAsync("http://ü.example.com/v2/"));

        ex.Message.ShouldContain("Blocked connection to restricted address");
    }

    // Clash/TUN fake-IP DNS resolves public hostnames to 198.18.0.0/15 (RFC 2544 benchmarking range).
    // Public hostname connections must be allowed through fake-IP, while literal 198.18.x.x URLs remain blocked.
    [Fact]
    public async Task PublicOnlyHandler_AllowsFakeIpDnsForPublicHostname_AndBlocksLiteralFakeIpAddress()
    {
        var resolvedHostname = false;
        using var handler = ExternalFeedHttpClient.CreateHandler(
            publicOnly: true,
            resolveDns: (host, _) =>
            {
                resolvedHostname = host == "auth.docker.io";
                return Task.FromResult<IPAddress[]>([IPAddress.Parse("198.18.0.42")]);
            });
        handler.UseProxy = false;
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(300) };

        var hostnameEx = await Should.ThrowAsync<Exception>(() =>
            client.GetAsync("https://auth.docker.io/token"));

        resolvedHostname.ShouldBeTrue();
        hostnameEx.Message.ShouldNotContain("Blocked connection to restricted address");

        var literalEx = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetAsync("https://198.18.0.42/token"));

        literalEx.Message.ShouldContain("Blocked connection to restricted address");
    }

    [Theory]
    [InlineData("http://10.0.1.5:5000/charts/index.yaml", "http://10.0.1.6:8080/mirror/index.yaml", true, true)]
    [InlineData("https://10.0.1.5/charts/index.yaml", "https://192.168.1.9/index.yaml", true, true)]
    [InlineData("http://10.0.1.5/charts/index.yaml", "http://169.254.169.254/latest/meta-data", true, false)]
    [InlineData("http://10.0.1.5/charts/index.yaml", "http://169.254.1.10/index.yaml", true, false)]
    [InlineData("http://10.0.1.5/charts/index.yaml", "http://127.0.0.1:8080/index.yaml", true, false)]
    [InlineData("http://localhost:8080/charts/index.yaml", "http://10.0.1.5/index.yaml", true, true)]
    [InlineData("http://127.0.0.1:8080/charts/index.yaml", "http://127.0.0.1:9000/index.yaml", true, true)]
    [InlineData("https://10.0.1.5/charts/index.yaml", "http://10.0.1.6/index.yaml", true, false)]
    [InlineData("https://charts.example.com/index.yaml", "https://10.0.1.5/index.yaml", false, false)]
    [InlineData("https://charts.example.com/index.yaml", "https://cdn.example.net/index.yaml", false, true)]
    public void RedirectTargetPolicy_AllowsIntranetToIntranet_BlocksMetadataLoopbackAndPublicToIntranet(
        string initial, string target, bool allowIntranet, bool expected)
    {
        var initialUri = new Uri(initial);
        var nextUri = new Uri(target);

        ExternalFeedHttpClient.IsAllowedRedirectTarget(initialUri, initialUri, nextUri, publicOnly: false, allowIntranet)
            .ShouldBe(expected);
    }

    [Fact]
    public async Task IntranetDockerRegistry_WithTokenServiceOnAnotherPort_ListsVersionsAndUsesNonPublicClient()
    {
        var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        challenge.Headers.WwwAuthenticate.Add(new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", "realm=\"http://10.0.1.5:5001/token\",service=\"registry\""));
        var stub = new RecordingStub([
            challenge,
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"token":"intranet-jwt"}""") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tags":["1.0.0"]}""") }
        ]);
        var factory = new TrackingExternalFeedClientFactory(stub);
        var feed = new ExternalFeed { FeedType = "Docker", FeedUri = "http://10.0.1.5:5000", Username = "u", Password = "p" };

        var listing = await new DockerPackageVersionStrategy(factory).ReadCompleteVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["1.0.0"]);
        factory.PublicOnlyFlags.ShouldAllBe(flag => flag == false);
        stub.Requests[1].ShouldBe(("10.0.1.5", 5001, "Basic"));
    }

    [Fact]
    public async Task IntranetHelmFeed_RedirectingToAnotherIntranetHost_FollowsRedirectStrippingAuth()
    {
        var redirect = new HttpResponseMessage(HttpStatusCode.Found);
        redirect.Headers.Location = new Uri("http://10.0.1.6:8080/charts/index.yaml");
        var stub = new RecordingStub([
            redirect,
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("entries:\n  web:\n    - version: 1.2.3\n") }
        ]);
        var factory = new TrackingExternalFeedClientFactory(stub);
        var feed = new ExternalFeed { FeedType = "Helm", FeedUri = "http://10.0.1.5/charts", Username = "u", Password = "p" };

        var listing = await new HelmPackageVersionStrategy(factory).ReadCompleteVersionsAsync(feed, "web", default);

        listing.Completed.ShouldBeTrue();
        listing.Versions.ShouldBe(["1.2.3"]);
        factory.PublicOnlyFlags.ShouldAllBe(flag => flag == false);
        stub.Requests[0].ShouldBe(("10.0.1.5", 80, "Basic"));
        stub.Requests[1].ShouldBe(("10.0.1.6", 8080, null));
    }

    private sealed class TrackingExternalFeedClientFactory(HttpMessageHandler handler)
        : ISquidHttpClientFactory, IExternalFeedHttpClientFactory
    {
        public List<bool> PublicOnlyFlags { get; } = [];

        public HttpClient CreateExternalFeedClient(TimeSpan? timeout = null, Dictionary<string, string> headers = null, bool publicOnly = false)
        {
            PublicOnlyFlags.Add(publicOnly);
            return new HttpClient(handler, disposeHandler: false);
        }

        public HttpClient CreateClient(TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null) =>
            new(handler, disposeHandler: false);

        public Task<T> GetAsync<T>(string requestUrl, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false) => throw new NotImplementedException();
        public Task<T> PostAsync<T>(string requestUrl, HttpContent content, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false) => throw new NotImplementedException();
        public Task<T> PutAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<T> DeleteAsync<T>(string requestUrl, HttpContent content = null, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<T> PostAsJsonAsync<T>(string requestUrl, object value, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false) => throw new NotImplementedException();
        public Task<HttpResponseMessage> PostAsJsonAsync(string requestUrl, object value, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true) => throw new NotImplementedException();
        public Task<T> PostAsStreamAsync<T>(string requestUrl, object value, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false) => throw new NotImplementedException();
        public Task<T> PostAsMultipartAsync<T>(string requestUrl, Dictionary<string, string> formData, Dictionary<string, (byte[], string)> fileData, CancellationToken cancellationToken, TimeSpan? timeout = null, bool beginScope = false, Dictionary<string, string> headers = null, bool shouldLogError = true, bool isNeedToReadErrorContent = false) => throw new NotImplementedException();
    }

    private sealed class RecordingStub(IEnumerable<HttpResponseMessage> answers) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _answers = new(answers);
        public List<(string Host, int Port, string AuthScheme)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri.IdnHost, request.RequestUri.Port, request.Headers.Authorization?.Scheme));
            return Task.FromResult(_answers.Dequeue());
        }
    }
}
