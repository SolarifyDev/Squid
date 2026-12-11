using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Squid.Core.Settings.SelfCert;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy server-configuration route of ServerConfigurationController over HTTP through the real API host on a fresh,
/// isolated Postgres database, read by an administrator and by a person holding no role — compared with what the unmodified controller on main
/// answered (captured once and pinned here). The test host generates its self-certificate per run, so the pinned thumbprint is that
/// certificate's, read off the host's setting. Only the deprecation headers a migration adds and the per-request X-Correlation-ID value may
/// differ.
/// </summary>
[Trait("Category", "E2E")]
public class ServerConfigurationLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ServerConfigurationLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<ServerConfigurationLegacyResponsesPinnedE2ETests> _fixture;

    public ServerConfigurationLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ServerConfigurationLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");
        var thumbprint = HostCertificateThumbprint();

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, Script(thumbprint));
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, Script(thumbprint));
    }

    private static IEnumerable<LegacyPin> Script(string thumbprint)
    {
        yield return new LegacyPin("GET", "/api/server-configuration", null, $$"""200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"serverUrl":"","commsUrl":"","serverThumbprint":"{{thumbprint}}","pollingEnabled":false,"pollingPort":10943}""");
    }

    private string HostCertificateThumbprint()
    {
        var selfCert = _fixture.Services.GetRequiredService<SelfCertSetting>();

        using var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(selfCert.Base64), selfCert.Password);

        return certificate.Thumbprint;
    }
}
