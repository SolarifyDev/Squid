using System.Xml.Linq;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves AWS credentials with STS, the service every AWS identity can call: an access key asks GetCallerIdentity, a role
/// account assumes its role with its key, an OIDC account assumes its role with its web identity token. Each answer names
/// the identity (an ARN). Uses the global endpoint, so keys of the China and GovCloud partitions are not covered.
/// </summary>
public class AwsCredentialTester(ISquidHttpClientFactory httpClientFactory, TimeProvider clock = null) : IAccountCredentialTester
{
    public const string Endpoint = "https://sts.amazonaws.com/";
    private const string ContentType = "application/x-www-form-urlencoded; charset=utf-8";
    private const string SessionName = "squid-connection-test";

    private static readonly XNamespace Sts = "https://sts.amazonaws.com/doc/2011-06-15/";

    public bool CanTest(AccountType accountType) => accountType is AccountType.AmazonWebServicesAccount or AccountType.AmazonWebServicesRoleAccount or AccountType.AmazonWebServicesOidcAccount;

    public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) => credentials switch
    {
        AwsCredentials key => CallAsync(Form(("Action", "GetCallerIdentity")), key.AccessKey, key.SecretKey, "GetCallerIdentityResult", ct),
        AwsRoleCredentials role => CallAsync(Form(("Action", "AssumeRole"), ("RoleArn", role.RoleArn), ("RoleSessionName", SessionName), ("DurationSeconds", "900"), ("ExternalId", role.ExternalId)), role.AccessKey, role.SecretKey, "AssumeRoleResult", ct),
        AwsOidcCredentials oidc => CallAsync(Form(("Action", "AssumeRoleWithWebIdentity"), ("RoleArn", oidc.RoleArn), ("RoleSessionName", SessionName), ("WebIdentityToken", oidc.WebIdentityToken)), null, null, "AssumeRoleWithWebIdentityResult", ct),
        _ => Task.FromResult(CredentialTestResults.Failed("The account has no AWS credentials to test."))
    };

    // An access key signs the call; the web identity call carries its token in the body and is not signed.
    private async Task<ConnectionTestResult> CallAsync(string body, string accessKey, string secretKey, string resultElement, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };

        if (accessKey != null)
            AwsSigV4.Sign(request, body, ContentType, accessKey, secretKey ?? string.Empty, "us-east-1", "sts", (clock ?? TimeProvider.System).GetUtcNow());

        using var client = httpClientFactory.CreateClient();
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);

        var xml = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        return response.IsSuccessStatusCode ? Passed(xml, resultElement) : Refused(xml);
    }

    private static ConnectionTestResult Passed(string xml, string resultElement)
    {
        var result = XDocument.Parse(xml).Descendants(Sts + resultElement).FirstOrDefault();
        var arn = result?.Element(Sts + "Arn")?.Value ?? result?.Element(Sts + "AssumedRoleUser")?.Element(Sts + "Arn")?.Value;

        return CredentialTestResults.Passed($"AWS accepted the credentials as {arn}.", arn);
    }

    private static ConnectionTestResult Refused(string xml)
    {
        var (code, message) = ReadError(xml);

        return CredentialTestResults.Failed(Explain(code, message), $"{code}: {message}");
    }

    internal static string Explain(string code, string message) => code switch
    {
        "InvalidClientTokenId" => "AWS rejected the access key: InvalidClientTokenId — the key is wrong or deactivated.",
        "SignatureDoesNotMatch" => "AWS rejected the secret key: SignatureDoesNotMatch — the secret key does not belong to this access key.",
        "AccessDenied" => "AWS refused to let these credentials assume the role: AccessDenied — check the role ARN, its trust policy and the external id.",
        "InvalidIdentityToken" or "ExpiredTokenException" or "ExpiredToken" => $"AWS rejected the web identity token: {code} — it has expired or the role does not trust its issuer.",
        "ValidationError" => $"AWS rejected the request: {message}",
        _ => $"AWS refused the credentials: {code} — {message}"
    };

    private static (string Code, string Message) ReadError(string xml)
    {
        try
        {
            var error = XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Error");

            return (error?.Elements().FirstOrDefault(e => e.Name.LocalName == "Code")?.Value ?? "Unknown", error?.Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value ?? xml);
        }
        catch (System.Xml.XmlException)
        {
            return ("Unknown", xml);
        }
    }

    private static string Form(params (string Name, string Value)[] fields) => string.Join("&", fields.Concat(new[] { (Name: "Version", Value: "2011-06-15") }).Where(f => !string.IsNullOrEmpty(f.Value)).Select(f => $"{Uri.EscapeDataString(f.Name)}={Uri.EscapeDataString(f.Value)}"));
}
