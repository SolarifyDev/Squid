using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Squid.Core.Services.Server;
using Squid.Core.Settings.Halibut;
using Squid.Core.Settings.SelfCert;
using Squid.Core.Settings.Server;

namespace Squid.UnitTests.Services.Server;

public class ServerConfigurationServiceTests
{
    [Theory]
    [InlineData("https://squid.example.com", "", 10943, "https://squid.example.com:10943/")]  // derived from the server URL's host and the polling port
    [InlineData("https://squid.example.com:8443/app", "", 2000, "https://squid.example.com:2000/")]  // the server URL's port and path never leak into it
    [InlineData("https://squid.example.com", "https://comms.example.com:443/", 10943, "https://comms.example.com:443/")]  // an explicit comms URL wins
    [InlineData("", "", 10943, "")]  // no server URL, nothing to derive from
    [InlineData("not a url", "", 10943, "")]  // an unparsable server URL derives nothing
    public void Get_ResolvesTheCommsUrl(string externalUrl, string commsUrl, int pollingPort, string expected)
    {
        var configuration = Service(externalUrl, commsUrl, pollingPort, new SelfCertSetting()).Get();

        configuration.ServerUrl.ShouldBe(externalUrl);
        configuration.CommsUrl.ShouldBe(expected);
        configuration.PollingPort.ShouldBe(pollingPort);
    }

    [Fact]
    public void Get_WithoutASelfCertificate_AnswersAnEmptyThumbprint()
    {
        Service("https://squid.example.com", "", 10943, new SelfCertSetting()).Get().ServerThumbprint.ShouldBe(string.Empty);
    }

    [Fact]
    public void Get_WithASelfCertificate_AnswersItsThumbprint()
    {
        using var certificate = SelfSignedCertificate();
        var selfCert = new SelfCertSetting { Base64 = Convert.ToBase64String(certificate.Export(X509ContentType.Pfx, "secret")), Password = "secret" };

        Service("https://squid.example.com", "", 10943, selfCert).Get().ServerThumbprint.ShouldBe(certificate.Thumbprint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Get_AnswersWhetherPollingIsEnabled(bool enabled)
    {
        var halibut = new HalibutSetting { Polling = new PollingSettings { Enabled = enabled } };

        new ServerConfigurationService(new ServerUrlSetting(), halibut, new SelfCertSetting()).Get().PollingEnabled.ShouldBe(enabled);
    }

    private static ServerConfigurationService Service(string externalUrl, string commsUrl, int pollingPort, SelfCertSetting selfCert)
    {
        var serverUrl = new ServerUrlSetting { ExternalUrl = externalUrl, CommsUrl = commsUrl };
        var halibut = new HalibutSetting { Polling = new PollingSettings { Port = pollingPort } };

        return new ServerConfigurationService(serverUrl, halibut, selfCert);
    }

    private static X509Certificate2 SelfSignedCertificate()
    {
        using var key = RSA.Create(2048);

        return new CertificateRequest("CN=squid-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}
