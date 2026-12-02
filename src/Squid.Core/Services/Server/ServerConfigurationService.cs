using System.Security.Cryptography.X509Certificates;
using Squid.Core.Settings.Halibut;
using Squid.Core.Settings.SelfCert;
using Squid.Core.Settings.Server;
using Squid.Message.Models.Server;

namespace Squid.Core.Services.Server;

public class ServerConfigurationService(ServerUrlSetting serverUrlSetting, HalibutSetting halibutSetting, SelfCertSetting selfCertSetting) : IServerConfigurationService
{
    public ServerConfigurationDto Get()
    {
        var serverUrl = serverUrlSetting.ExternalUrl;

        return new ServerConfigurationDto
        {
            ServerUrl = serverUrl,
            CommsUrl = ResolveCommsUrl(serverUrl),
            ServerThumbprint = ResolveThumbprint(),
            PollingEnabled = halibutSetting.Polling.Enabled,
            PollingPort = halibutSetting.Polling.Port
        };
    }

    private string ResolveCommsUrl(string serverUrl)
    {
        if (!string.IsNullOrWhiteSpace(serverUrlSetting.CommsUrl)) return serverUrlSetting.CommsUrl;

        if (string.IsNullOrWhiteSpace(serverUrl)) return string.Empty;

        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return string.Empty;

        return $"https://{uri.Host}:{halibutSetting.Polling.Port}/";
    }

    private string ResolveThumbprint()
    {
        if (string.IsNullOrWhiteSpace(selfCertSetting.Base64)) return string.Empty;

        var certBytes = Convert.FromBase64String(selfCertSetting.Base64);
        var cert = X509CertificateLoader.LoadPkcs12(certBytes, selfCertSetting.Password, X509KeyStorageFlags.MachineKeySet);

        return cert.Thumbprint;
    }
}
