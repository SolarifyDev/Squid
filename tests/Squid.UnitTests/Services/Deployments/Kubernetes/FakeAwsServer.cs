using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// STS (query API: AssumeRole, AssumeRoleWithWebIdentity, GetCallerIdentity) and EKS (DescribeCluster) on a local HTTP
/// port, for the real squid-calamari binary to call through <c>AWS_ENDPOINT_URL_STS</c> / <c>AWS_ENDPOINT_URL_EKS</c>, the
/// AWS SDK endpoint variables the AWS CLI honours too. Each operation answers with the next response queued for it;
/// every request is recorded (operation, form body, Authorization header), so a test proves the calls, their order and
/// the key that signed each. A response queued for a region answers only requests signed for that region (the region in
/// the SigV4 credential scope), the way each regional STS endpoint answers for itself.
/// </summary>
public sealed class FakeAwsServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(int Status, string Body, string ErrorType)>> _responses = new();

    private FakeAwsServer()
    {
        var port = FakeEksApiServer.FreePort();
        var builder = WebApplication.CreateSlimBuilder();

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port));

        _app = builder.Build();
        _app.Run(ServeAsync);

        Url = $"http://127.0.0.1:{port}";
    }

    public static async Task<FakeAwsServer> StartAsync()
    {
        var server = new FakeAwsServer();

        await server._app.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));

        return server;
    }

    public string Url { get; }

    public string HostAndPort => new Uri(Url).Authority;

    /// <summary>When set, every request waits this long before answering (to prove the client's timeout is bounded).</summary>
    public TimeSpan Delay { get; set; }

    public ConcurrentQueue<(string Operation, string Body, string Authorization)> Requests { get; } = new();

    public FakeAwsServer Respond(string operation, int status, string body, string errorType = null, string region = null)
    {
        _responses.GetOrAdd(region == null ? operation : $"{operation}@{region}", _ => new()).Enqueue((status, body, errorType));

        return this;
    }

    public FakeAwsServer AssumedRole(string operation, string accessKey, string secret, string session, string arn) => Respond(operation, 200, $"""
        <{operation}Response xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><{operation}Result>
          <Credentials><AccessKeyId>{accessKey}</AccessKeyId><SecretAccessKey>{secret}</SecretAccessKey><SessionToken>{session}</SessionToken><Expiration>2099-01-01T00:00:00Z</Expiration></Credentials>
          <AssumedRoleUser><Arn>{arn}</Arn><AssumedRoleId>AROA:squid-deploy</AssumedRoleId></AssumedRoleUser>
        </{operation}Result></{operation}Response>
        """);

    public FakeAwsServer StsError(string operation, int status, string code, string message, string region = null) => Respond(operation, status, $"""<ErrorResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><Error><Type>Sender</Type><Code>{code}</Code><Message>{message}</Message></Error><RequestId>r</RequestId></ErrorResponse>""", region: region);

    /// <summary>The region a request was signed for: the third part of its SigV4 credential scope (key/date/region/service/aws4_request).</summary>
    public static string SigningRegion(string authorization) => authorization.Split("Credential=", 2) is [_, var scope] ? scope.Split('/')[2] : null;

    public string[] Operations => Requests.Select(r => r.Operation).ToArray();

    private async Task ServeAsync(HttpContext context)
    {
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var operation = context.Request.Method == "GET" && context.Request.Path.StartsWithSegments("/clusters") ? "DescribeCluster" : System.Web.HttpUtility.ParseQueryString(body)["Action"] ?? "Unknown";

        Requests.Enqueue((operation, body, context.Request.Headers.Authorization.ToString()));

        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, context.RequestAborted).ContinueWith(_ => { });

        var (status, responseBody, errorType) = Next($"{operation}@{SigningRegion(context.Request.Headers.Authorization.ToString())}") ?? Next(operation) ?? (500, $"no response queued for {operation}", null);

        context.Response.StatusCode = status;
        if (errorType != null) context.Response.Headers["x-amzn-ErrorType"] = errorType;

        await context.Response.WriteAsync(responseBody);
    }

    private (int, string, string)? Next(string key) => _responses.TryGetValue(key, out var queue) && queue.TryDequeue(out var next) ? next : null;

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* best-effort */ }

        await _app.DisposeAsync();
    }
}
