using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Squid.Core.Services.Deployments.Account.Testing.Testers;
using Squid.Message.Models.Deployments.Account;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

public class KeyCredentialTesterTests
{
    // ── SSH key pair ────────────────────────────────────────────────────────

    private static string RsaPem() { using var rsa = RSA.Create(2048); return rsa.ExportRSAPrivateKeyPem(); }

    [Fact]
    public async Task Ssh_KeyThatOpens_Passes()
    {
        var result = await new SshKeyPairCredentialTester().TestAsync(new SshKeyPairCredentials { Username = "deploy", PrivateKeyFile = RsaPem() }, CancellationToken.None);

        result.Successful.ShouldBeTrue(result.Output);
    }

    [Fact]
    public async Task Ssh_DamagedKey_FailsWithAPlainCause()
    {
        var result = await new SshKeyPairCredentialTester().TestAsync(new SshKeyPairCredentials { Username = "deploy", PrivateKeyFile = "-----BEGIN RSA PRIVATE KEY-----\nAAAA\n-----END RSA PRIVATE KEY-----" }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe("The private key cannot be read: it is damaged or not an SSH private key.");
    }

    [Fact]
    public async Task Ssh_EncryptedKeyWithTheWrongPassphrase_Fails()
    {
        using var rsa = RSA.Create(2048);
        var encrypted = rsa.ExportEncryptedPkcs8PrivateKeyPem("right-passphrase", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000));

        var wrong = await new SshKeyPairCredentialTester().TestAsync(new SshKeyPairCredentials { Username = "u", PrivateKeyFile = encrypted, PrivateKeyPassphrase = "wrong" }, CancellationToken.None);
        var right = await new SshKeyPairCredentialTester().TestAsync(new SshKeyPairCredentials { Username = "u", PrivateKeyFile = encrypted, PrivateKeyPassphrase = "right-passphrase" }, CancellationToken.None);

        wrong.Successful.ShouldBeFalse();
        wrong.Cause.ShouldContain("passphrase is wrong");
        right.Successful.ShouldBeTrue(right.Output);
    }

    [Fact]
    public async Task Ssh_NoKey_Fails()
    {
        (await new SshKeyPairCredentialTester().TestAsync(new SshKeyPairCredentials { Username = "u" }, CancellationToken.None)).Successful.ShouldBeFalse();
    }

    // ── Client certificate ──────────────────────────────────────────────────

    private static (string Cert, string Key) Pair(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=deployer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(notBefore, notAfter);

        return (cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task ClientCertificate_MatchingAndInDate_Passes()
    {
        var (cert, key) = Pair(Now.AddDays(-1), Now.AddDays(30));

        var result = await new ClientCertificateCredentialTester().TestAsync(new ClientCertificateCredentials { ClientCertificateData = cert, ClientCertificateKeyData = key }, CancellationToken.None);

        result.Successful.ShouldBeTrue(result.Output);
        result.Identity.ShouldBe("CN=deployer");
    }

    [Fact]
    public async Task ClientCertificate_KeyOfAnotherCertificate_Fails()
    {
        var (cert, _) = Pair(Now.AddDays(-1), Now.AddDays(30));
        var (_, otherKey) = Pair(Now.AddDays(-1), Now.AddDays(30));

        var result = await new ClientCertificateCredentialTester().TestAsync(new ClientCertificateCredentials { ClientCertificateData = cert, ClientCertificateKeyData = otherKey }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe("The private key does not belong to the client certificate.");
    }

    [Fact]
    public async Task ClientCertificate_Expired_Fails_NamingTheDate()
    {
        var (cert, key) = Pair(Now.AddDays(-30), Now.AddDays(-2));

        var result = await new ClientCertificateCredentialTester().TestAsync(new ClientCertificateCredentials { ClientCertificateData = cert, ClientCertificateKeyData = key }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldStartWith("The client certificate expired on ");
    }

    [Fact]
    public async Task ClientCertificate_NotYetValid_Fails()
    {
        var (cert, key) = Pair(Now.AddDays(2), Now.AddDays(30));

        (await new ClientCertificateCredentialTester().TestAsync(new ClientCertificateCredentials { ClientCertificateData = cert, ClientCertificateKeyData = key }, CancellationToken.None)).Cause.ShouldStartWith("The client certificate is not valid until");
    }

    [Fact]
    public async Task ClientCertificate_NotPem_Fails()
    {
        (await new ClientCertificateCredentialTester().TestAsync(new ClientCertificateCredentials { ClientCertificateData = "nope", ClientCertificateKeyData = "nope" }, CancellationToken.None)).Cause.ShouldBe("The client certificate or its key cannot be read: both must be PEM.");
    }
}
