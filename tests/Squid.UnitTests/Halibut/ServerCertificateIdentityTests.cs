using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Squid.Core.Halibut;
using Squid.Core.Settings.SelfCert;

namespace Squid.UnitTests.Halibut;

public sealed class ServerCertificateIdentityTests
{
    private const string Password = "pw";

    [Fact]
    public void NoRotationConfigured_NextIsNullAndNothingIsRetired()
    {
        var current = NewCert("CN=current");
        var identity = new ServerCertificateIdentity(Setting(current));

        identity.Current.ShouldBe(current.Thumbprint);
        identity.Next.ShouldBeNull();
        identity.Retired.ShouldBeEmpty();
    }

    [Fact]
    public void NextConfigured_ResolvesItsThumbprint()
    {
        var current = NewCert("CN=current");
        var next = NewCert("CN=next");

        new ServerCertificateIdentity(Setting(current, next)).Next.ShouldBe(next.Thumbprint);
    }

    [Fact]
    public void NextSameAsCurrent_IsNoRotation()
    {
        var current = NewCert("CN=current");

        new ServerCertificateIdentity(Setting(current, current)).Next.ShouldBeNull();
    }

    [Fact]
    public void UnloadableNext_IsIgnored_AndNeverFailsTheServer()
    {
        var setting = Setting(NewCert("CN=current"));

        setting.NextBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 });

        var identity = new ServerCertificateIdentity(setting);

        identity.Next.ShouldBeNull();
        identity.Current.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void NoIdentityAtAll_CurrentIsEmpty()
    {
        new ServerCertificateIdentity(new SelfCertSetting()).Current.ShouldBeEmpty();
    }

    [Fact]
    public void Retired_IsParsed_UpperCased_AndNeverContainsTheCurrentCertificate()
    {
        var current = NewCert("CN=current");
        var setting = Setting(current);

        setting.Retired = $"aaaa, bbbb ,{current.Thumbprint.ToLowerInvariant()}";

        new ServerCertificateIdentity(setting).Retired.ShouldBe(new[] { "AAAA", "BBBB" });
    }

    [Fact]
    public void Setting_BindsTheNestedConfigurationKeys()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["SelfCert:Base64"] = "cur", ["SelfCert:Password"] = "p", ["SelfCert:Next:Base64"] = "nxt", ["SelfCert:Next:Password"] = "np", ["SelfCert:Retired"] = "AA,BB"
        }).Build();

        var setting = new SelfCertSetting(configuration);

        setting.Base64.ShouldBe("cur");
        setting.NextBase64.ShouldBe("nxt");
        setting.NextPassword.ShouldBe("np");
        setting.Retired.ShouldBe("AA,BB");
    }

    [Fact]
    public void Setting_WithoutRotationKeys_LeavesThemNull()
    {
        var setting = new SelfCertSetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["SelfCert:Base64"] = "cur" }).Build());

        setting.NextBase64.ShouldBeNull();
        setting.Retired.ShouldBeNull();
    }

    private static SelfCertSetting Setting(X509Certificate2 current, X509Certificate2 next = null) => new()
    {
        Base64 = Convert.ToBase64String(current.Export(X509ContentType.Pfx, Password)),
        Password = Password,
        NextBase64 = next == null ? null : Convert.ToBase64String(next.Export(X509ContentType.Pfx, Password)),
        NextPassword = Password
    };

    private static X509Certificate2 NewCert(string subject)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx, Password), Password, X509KeyStorageFlags.Exportable);
    }
}
