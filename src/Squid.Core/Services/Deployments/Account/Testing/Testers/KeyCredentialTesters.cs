using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Squid.Core.Services.DeploymentExecution.Ssh;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>Proves an SSH key pair account offline: the private key opens, with the passphrase when it has one.</summary>
public class SshKeyPairCredentialTester : IAccountCredentialTester
{
    public bool CanTest(AccountType accountType) => accountType == AccountType.SshKeyPair;

    public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) => Task.FromResult(Test(credentials as SshKeyPairCredentials));

    // The key is opened exactly as an SSH deployment opens it, so a pass here means the deployment can use it.
    private static ConnectionTestResult Test(SshKeyPairCredentials ssh)
    {
        if (string.IsNullOrWhiteSpace(ssh?.PrivateKeyFile)) return CredentialTestResults.Failed("The account has no private key.");

        try
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(SshConnectionFactory.NormalizePem(ssh.PrivateKeyFile)));
            using var key = string.IsNullOrEmpty(ssh.PrivateKeyPassphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, ssh.PrivateKeyPassphrase);

            return CredentialTestResults.Passed($"The private key opens ({key.Key}). Whether a server accepts it shows when a target that uses it is tested.", ssh.Username);
        }
        catch (SshPassPhraseNullOrEmptyException)
        {
            return CredentialTestResults.Failed("The private key is protected by a passphrase: enter it.");
        }
        // SSH.NET reports an unreadable key through several unrelated exception types (ASN.1, crypto, format); any of them means it cannot be used.
        catch (Exception ex)
        {
            return CredentialTestResults.Failed(ssh.PrivateKeyPassphrase == null ? "The private key cannot be read: it is damaged or not an SSH private key." : "The private key cannot be opened: the passphrase is wrong, or the key is damaged.", ex.Message);
        }
    }
}

/// <summary>Proves a client certificate account offline: the certificate and key are readable, belong together and are in date.</summary>
public class ClientCertificateCredentialTester(TimeProvider clock = null) : IAccountCredentialTester
{
    public bool CanTest(AccountType accountType) => accountType == AccountType.ClientCertificate;

    public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) => Task.FromResult(Test(credentials as ClientCertificateCredentials, (clock ?? TimeProvider.System).GetUtcNow()));

    private static ConnectionTestResult Test(ClientCertificateCredentials certificate, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(certificate?.ClientCertificateData) || string.IsNullOrWhiteSpace(certificate.ClientCertificateKeyData)) return CredentialTestResults.Failed("Enter both the client certificate and its private key (PEM).");

        try
        {
            using var x509 = X509Certificate2.CreateFromPem(certificate.ClientCertificateData, certificate.ClientCertificateKeyData);

            return CheckDates(x509, now);
        }
        catch (CryptographicException ex)
        {
            return CredentialTestResults.Failed(ex.Message.Contains("does not match", StringComparison.OrdinalIgnoreCase) ? "The private key does not belong to the client certificate." : "The client certificate or its key cannot be read: both must be PEM.", ex.Message);
        }
    }

    private static ConnectionTestResult CheckDates(X509Certificate2 x509, DateTimeOffset now)
    {
        var notAfter = new DateTimeOffset(x509.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        var notBefore = new DateTimeOffset(x509.NotBefore.ToUniversalTime(), TimeSpan.Zero);

        if (now > notAfter) return CredentialTestResults.Failed($"The client certificate expired on {notAfter:yyyy-MM-dd}.");
        if (now < notBefore) return CredentialTestResults.Failed($"The client certificate is not valid until {notBefore:yyyy-MM-dd}.");

        return CredentialTestResults.Passed($"The certificate and key belong together and are valid until {notAfter:yyyy-MM-dd}. Whether a cluster accepts them shows when a target that uses them is tested.", x509.Subject);
    }
}
