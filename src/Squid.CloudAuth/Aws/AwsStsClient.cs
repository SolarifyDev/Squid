using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Squid.CloudAuth.Aws;

public sealed record AwsAssumeRoleRequest(string RoleArn, string SessionName, string ExternalId = null, int? DurationSeconds = null);

public sealed record AwsWebIdentityRequest(string RoleArn, string SessionName, string WebIdentityToken, int? DurationSeconds = null);

/// <summary>The identity AWS answered with (an ARN) and, for an assumed role, its temporary credentials.</summary>
public sealed record AwsStsResult(string Arn, AwsSigningCredentials Credentials);

/// <summary>
/// The three AWS STS query-API calls Squid makes (https://docs.aws.amazon.com/STS/latest/APIReference/): GetCallerIdentity
/// and AssumeRole are signed with an access key; AssumeRoleWithWebIdentity carries its token in the body and is not signed.
/// A refusal throws <see cref="AwsServiceException"/> with AWS's error code.
/// </summary>
public sealed class AwsStsClient(HttpClient http, Uri endpoint, string signingRegion, TimeProvider clock = null)
{
    public const string GlobalEndpoint = "https://sts.amazonaws.com/";
    private const string ContentType = "application/x-www-form-urlencoded; charset=utf-8";

    private static readonly XNamespace Sts = "https://sts.amazonaws.com/doc/2011-06-15/";

    public Uri Endpoint => endpoint;

    /// <summary>The regional endpoint (sts.&lt;region&gt;.amazonaws.com[.cn]) AWS CLI v2 uses for this region.</summary>
    public static AwsStsClient ForRegion(HttpClient http, string region, TimeProvider clock = null) => new(http, AwsEndpoints.ServiceUri("sts", region), region, clock);

    public Task<AwsStsResult> GetCallerIdentityAsync(AwsSigningCredentials credentials, CancellationToken ct) => CallAsync("GetCallerIdentity", Form(("Action", "GetCallerIdentity")), credentials, ct);

    public Task<AwsStsResult> AssumeRoleAsync(AwsSigningCredentials credentials, AwsAssumeRoleRequest role, CancellationToken ct) => CallAsync("AssumeRole", Form(("Action", "AssumeRole"), ("RoleArn", role.RoleArn), ("RoleSessionName", role.SessionName), ("DurationSeconds", role.DurationSeconds?.ToString()), ("ExternalId", role.ExternalId)), credentials, ct);

    public Task<AwsStsResult> AssumeRoleWithWebIdentityAsync(AwsWebIdentityRequest request, CancellationToken ct) => CallAsync("AssumeRoleWithWebIdentity", Form(("Action", "AssumeRoleWithWebIdentity"), ("RoleArn", request.RoleArn), ("RoleSessionName", request.SessionName), ("DurationSeconds", request.DurationSeconds?.ToString()), ("WebIdentityToken", request.WebIdentityToken)), null, ct);

    private async Task<AwsStsResult> CallAsync(string operation, string body, AwsSigningCredentials credentials, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded") };

        if (credentials != null)
            new AwsSigV4(credentials, signingRegion, "sts").Sign(request, body, ContentType, (clock ?? TimeProvider.System).GetUtcNow());

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            throw ReadError(operation, xml);

        return ReadResult(operation, xml);
    }

    private static AwsStsResult ReadResult(string operation, string xml)
    {
        var result = XDocument.Parse(xml).Descendants(Sts + operation + "Result").FirstOrDefault();
        var arn = result?.Element(Sts + "Arn")?.Value ?? result?.Element(Sts + "AssumedRoleUser")?.Element(Sts + "Arn")?.Value;
        var credentials = result?.Element(Sts + "Credentials");

        return new AwsStsResult(arn, credentials == null ? null : new AwsSigningCredentials(credentials.Element(Sts + "AccessKeyId")?.Value, credentials.Element(Sts + "SecretAccessKey")?.Value, credentials.Element(Sts + "SessionToken")?.Value));
    }

    private static AwsServiceException ReadError(string operation, string xml)
    {
        try
        {
            var error = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Error");

            return new AwsServiceException(operation, Child(error, "Code") ?? "Unknown", Child(error, "Message") ?? xml);
        }
        catch (XmlException)
        {
            return new AwsServiceException(operation, "Unknown", xml);
        }
    }

    private static string Child(XElement element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    private static string Form(params (string Name, string Value)[] fields) => string.Join("&", fields.Append((Name: "Version", Value: "2011-06-15")).Where(f => !string.IsNullOrEmpty(f.Value)).Select(f => $"{Uri.EscapeDataString(f.Name)}={Uri.EscapeDataString(f.Value)}"));
}
