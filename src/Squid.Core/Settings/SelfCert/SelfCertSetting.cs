namespace Squid.Core.Settings.SelfCert;

public class SelfCertSetting : IConfigurationSetting
{
    public SelfCertSetting() { }

    public SelfCertSetting(IConfiguration configuration)
    {
        Base64 = configuration.GetValue<string>("SelfCert:Base64");
        Password = configuration.GetValue<string>("SelfCert:Password");
        NextBase64 = configuration.GetValue<string>("SelfCert:Next:Base64");
        NextPassword = configuration.GetValue<string>("SelfCert:Next:Password");
        Retired = configuration.GetValue<string>("SelfCert:Retired");
    }

    public string Base64 { get; set; }

    public string Password { get; set; }

    /// <summary>
    /// Server-certificate rotation, step 1: the certificate the server will present after a promotion (a base64 PKCS#12, like
    /// <see cref="Base64"/>). While it is set the server keeps presenting <see cref="Base64"/> and tells every agent that can be told
    /// to trust this one too. Unset (the default) means no rotation is in progress and nothing changes.
    /// </summary>
    public string NextBase64 { get; set; }

    public string NextPassword { get; set; }

    /// <summary>
    /// Server-certificate rotation, last step: comma-separated thumbprints of certificates the server no longer uses (set after
    /// promoting: the retired certificate is the old <see cref="Base64"/>). The server tells every agent to stop trusting them.
    /// </summary>
    public string Retired { get; set; }
}