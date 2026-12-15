using System.Security.Cryptography;
using System.Text;
using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Settings;

/// <summary>
/// Identifies what a connection test checked: format, endpoint, model and key. Saving with the assistant enabled needs the stored fingerprint of the last
/// passing test to equal the one of the settings being saved, so changing any of the four invalidates the test. The value is encrypted where it is stored.
/// </summary>
public static class AssistantModelFingerprint
{
    public static string Compute(string format, ModelConnection connection)
    {
        var text = string.Join('\n', format, connection.Endpoint, connection.Model, connection.ApiKey ?? string.Empty);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}
