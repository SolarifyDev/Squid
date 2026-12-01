using System.Net;
using System.Net.Http;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// Stands in for AWS: answers each request with the next queued response and records what was sent (URL, headers, body),
/// so a test proves which calls were made, in which order, signed with which key. A request beyond the queue fails the test.
/// </summary>
public sealed class FakeAws : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = new();

    public FakeAws Respond(HttpStatusCode status, string body, params (string Name, string Value)[] headers)
    {
        _responses.Enqueue(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };

            foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);

            return response;
        });

        return this;
    }

    public FakeAws Unreachable(string message)
    {
        _responses.Enqueue(_ => throw new HttpRequestException(message));

        return this;
    }

    public HttpClient Client() => new(this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));

        if (_responses.Count == 0) throw new InvalidOperationException($"unexpected AWS call: {request.Method} {request.RequestUri}");

        return _responses.Dequeue()(request);
    }

    public static string Authorization(HttpRequestMessage request) => request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null;

    public static string StsError(string code, string message) => $"""<ErrorResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><Error><Type>Sender</Type><Code>{code}</Code><Message>{message}</Message></Error><RequestId>r</RequestId></ErrorResponse>""";

    public static string AssumedRole(string operation, string accessKey, string secret, string session, string arn) => $"""
        <{operation}Response xmlns="https://sts.amazonaws.com/doc/2011-06-15/">
          <{operation}Result>
            <Credentials><AccessKeyId>{accessKey}</AccessKeyId><SecretAccessKey>{secret}</SecretAccessKey><SessionToken>{session}</SessionToken><Expiration>2026-11-29T13:00:00Z</Expiration></Credentials>
            <AssumedRoleUser><Arn>{arn}</Arn><AssumedRoleId>AROA:squid-deploy</AssumedRoleId></AssumedRoleUser>
          </{operation}Result>
        </{operation}Response>
        """;

    public static string CallerIdentity(string arn) => $"""<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>{arn}</Arn><UserId>AIDA</UserId><Account>111122223333</Account></GetCallerIdentityResult></GetCallerIdentityResponse>""";
}

public sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
