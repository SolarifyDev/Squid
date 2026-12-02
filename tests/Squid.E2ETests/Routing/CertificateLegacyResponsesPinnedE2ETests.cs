using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of CertificateController over HTTP through the real API host on a fresh, isolated Postgres database —
/// successes, missing ids, a permission denial — compared with what the unmodified controller on main answered to the same script (captured
/// once and pinned here). A fixed certificate is imported so every answer is reproducible. Only the deprecation headers a migration adds,
/// the per-request <c>X-Correlation-ID</c> value and timestamps may differ. Responses carry no secret, only whether a password is stored.
/// </summary>
[Trait("Category", "E2E")]
public class CertificateLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<CertificateLegacyResponsesPinnedE2ETests>>
{
    public const string PinnedCertificatePem = "LS0tLS1CRUdJTiBDRVJUSUZJQ0FURS0tLS0tCk1JSUJuakNDQVVPZ0F3SUJBZ0lVTkhmUkFPd0U1SC9adnBEVGszU20xWlRPWVJvd0NnWUlLb1pJemowRUF3SXcKSXpFaE1COEdBMVVFQXd3WWMzRjFhV1F0Y0dsdWJtVmtMV05sY25ScFptbGpZWFJsTUNBWERUSTJNVEl3TVRFeQpNemd3T0ZvWUR6SXhNall4TVRBM01USXpPREE0V2pBak1TRXdId1lEVlFRRERCaHpjWFZwWkMxd2FXNXVaV1F0ClkyVnlkR2xtYVdOaGRHVXdXVEFUQmdjcWhrak9QUUlCQmdncWhrak9QUU1CQndOQ0FBUmtQaU1lcUZvb2cveEsKaENKdXZHUGpsTUg5Y3VOVGlJM2lPRy9zZmJoUjFxa2VabEMydTVBdDkvWVFBcy96cUdtYWRlN0lwMHdxVGxXZQp0TjNBdkVNQW8xTXdVVEFkQmdOVkhRNEVGZ1FVNzNnVFZlampMNm5Yd1EyN0szWm1KbkNUaThnd0h3WURWUjBqCkJCZ3dGb0FVNzNnVFZlampMNm5Yd1EyN0szWm1KbkNUaThnd0R3WURWUjBUQVFIL0JBVXdBd0VCL3pBS0JnZ3EKaGtqT1BRUURBZ05KQURCR0FpRUF5cW8xK0N1emtiOUlBY2FtR1V2RGtDNWFQOGs5NjZIa1JZWEFVTnloVzRNQwpJUUMzeGwxanJFMkJSa1JaZVV2QlpSQkl3bW9QcDEvTUlsU1haSFV3eWRJQ1hBPT0KLS0tLS1FTkQgQ0VSVElGSUNBVEUtLS0tLQo=";

    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<CertificateLegacyResponsesPinnedE2ETests> _fixture;

    public CertificateLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<CertificateLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
    }

    private static IEnumerable<LegacyPin> OwnerScript()
    {
        yield return new LegacyPin("GET", "/api/certificates/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"certificates":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/create", $"{{\"spaceId\":1,\"name\":\"pinned-certificate\",\"notes\":\"pinned\",\"certificateData\":\"{PinnedCertificatePem}\"}}", Ok + """ {"data":{"certificate":{"id":1,"spaceId":1,"name":"pinned-certificate","notes":"pinned","certificateDataFormat":2,"passwordHasValue":false,"thumbprint":"EDE90E424280FBEC42960FFA5E2C4E10EC69203F","subjectDistinguishedName":"CN=squid-pinned-certificate","subjectCommonName":"squid-pinned-certificate","issuerDistinguishedName":"CN=squid-pinned-certificate","issuerCommonName":"squid-pinned-certificate","selfSigned":true,"notAfter":"<timestamp>","notBefore":"<timestamp>","isExpired":false,"hasPrivateKey":false,"version":3,"serialNumber":"3477D100EC04E47FD9BE90D39374A6D594CE611A","signatureAlgorithmName":"sha256ECDSA","subjectAlternativeNames":[],"environmentIds":[],"archived":null,"replacedBy":null,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/update", "{\"id\":1,\"spaceId\":1,\"name\":\"pinned-renamed\",\"notes\":\"renamed\",\"environmentIds\":[]}", Ok + """ {"data":{"certificate":{"id":1,"spaceId":1,"name":"pinned-renamed","notes":"renamed","certificateDataFormat":2,"passwordHasValue":false,"thumbprint":"EDE90E424280FBEC42960FFA5E2C4E10EC69203F","subjectDistinguishedName":"CN=squid-pinned-certificate","subjectCommonName":"squid-pinned-certificate","issuerDistinguishedName":"CN=squid-pinned-certificate","issuerCommonName":"squid-pinned-certificate","selfSigned":true,"notAfter":"<timestamp>","notBefore":"<timestamp>","isExpired":false,"hasPrivateKey":false,"version":3,"serialNumber":"3477D100EC04E47FD9BE90D39374A6D594CE611A","signatureAlgorithmName":"sha256ECDSA","subjectAlternativeNames":[],"environmentIds":[],"archived":null,"replacedBy":null,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/update", "{\"id\":987654,\"spaceId\":1,\"name\":\"missing\"}", Ok + """ {"msg":"Certificate not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/replace", $"{{\"id\":1,\"spaceId\":1,\"certificateData\":\"{PinnedCertificatePem}\"}}", Ok + """ {"data":{"certificate":{"id":2,"spaceId":1,"name":"pinned-renamed","notes":"renamed","certificateDataFormat":2,"passwordHasValue":false,"thumbprint":"EDE90E424280FBEC42960FFA5E2C4E10EC69203F","subjectDistinguishedName":"CN=squid-pinned-certificate","subjectCommonName":"squid-pinned-certificate","issuerDistinguishedName":"CN=squid-pinned-certificate","issuerCommonName":"squid-pinned-certificate","selfSigned":true,"notAfter":"<timestamp>","notBefore":"<timestamp>","isExpired":false,"hasPrivateKey":false,"version":3,"serialNumber":"3477D100EC04E47FD9BE90D39374A6D594CE611A","signatureAlgorithmName":"sha256ECDSA","subjectAlternativeNames":[],"environmentIds":[],"archived":null,"replacedBy":null,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/replace", $"{{\"id\":987654,\"spaceId\":1,\"certificateData\":\"{PinnedCertificatePem}\"}}", Ok + """ {"msg":"Certificate not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/certificates/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":2,"certificates":[{"id":2,"spaceId":1,"name":"pinned-renamed","notes":"renamed","certificateDataFormat":2,"passwordHasValue":false,"thumbprint":"EDE90E424280FBEC42960FFA5E2C4E10EC69203F","subjectDistinguishedName":"CN=squid-pinned-certificate","subjectCommonName":"squid-pinned-certificate","issuerDistinguishedName":"CN=squid-pinned-certificate","issuerCommonName":"squid-pinned-certificate","selfSigned":true,"notAfter":"<timestamp>","notBefore":"<timestamp>","isExpired":false,"hasPrivateKey":false,"version":3,"serialNumber":"3477D100EC04E47FD9BE90D39374A6D594CE611A","signatureAlgorithmName":"sha256ECDSA","subjectAlternativeNames":[],"environmentIds":[],"archived":null,"replacedBy":null,"lastModifiedDate":"<timestamp>","lastModifiedBy":3},{"id":1,"spaceId":1,"name":"pinned-renamed","notes":"renamed","certificateDataFormat":2,"passwordHasValue":false,"thumbprint":"EDE90E424280FBEC42960FFA5E2C4E10EC69203F","subjectDistinguishedName":"CN=squid-pinned-certificate","subjectCommonName":"squid-pinned-certificate","issuerDistinguishedName":"CN=squid-pinned-certificate","issuerCommonName":"squid-pinned-certificate","selfSigned":true,"notAfter":"<timestamp>","notBefore":"<timestamp>","isExpired":false,"hasPrivateKey":false,"version":3,"serialNumber":"3477D100EC04E47FD9BE90D39374A6D594CE611A","signatureAlgorithmName":"sha256ECDSA","subjectAlternativeNames":[],"environmentIds":[],"archived":"<timestamp>","replacedBy":2,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/delete", "{\"ids\":[1,2,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/certificates/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"certificates":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/certificates/create", "{\"spaceId\":1,\"name\":\"denied\"}", Ok + """ {"msg":"Permission denied: AccountCreate. Permission AccountCreate not granted to user Missing permission 'AccountCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'AccountCreate' to their existing role.","code":403,"missingPermission":"AccountCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/certificates/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: AccountDelete. Permission AccountDelete not granted to user Missing permission 'AccountDelete'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'AccountDelete' to their existing role.","code":403,"missingPermission":"AccountDelete","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }
}
