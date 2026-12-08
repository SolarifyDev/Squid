namespace Squid.Message.Models.Server;

/// <summary>How agents reach this server: its public URL, the URL polling agents connect to, the thumbprint they trust and the polling listener.</summary>
public class ServerConfigurationDto
{
    public string ServerUrl { get; set; }
    public string CommsUrl { get; set; }
    public string ServerThumbprint { get; set; }
    public bool PollingEnabled { get; set; }
    public int PollingPort { get; set; }
}
