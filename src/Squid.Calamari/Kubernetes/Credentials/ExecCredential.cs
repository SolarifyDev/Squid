using System.Text.Json;
using System.Text.Json.Nodes;

namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>
/// The client-go exec credential plugin protocol (https://kubernetes.io/docs/reference/access-authn-authz/authentication/#client-go-credential-plugins):
/// kubectl passes <c>KUBERNETES_EXEC_INFO</c> (an ExecCredential naming the apiVersion it speaks) and reads an
/// ExecCredential with <c>status.token</c> and <c>status.expirationTimestamp</c> from stdout.
/// </summary>
public static class ExecCredential
{
    public const string ExecInfoVariable = "KUBERNETES_EXEC_INFO";
    public const string DefaultApiVersion = "client.authentication.k8s.io/v1beta1";

    private static readonly string[] SupportedApiVersions = { DefaultApiVersion, "client.authentication.k8s.io/v1" };

    public static string Serialize(KubeCredential credential, string execInfo)
    {
        var status = new JsonObject { ["expirationTimestamp"] = credential.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["token"] = credential.Token };

        return new JsonObject { ["kind"] = "ExecCredential", ["apiVersion"] = ApiVersion(execInfo), ["spec"] = new JsonObject(), ["status"] = status }.ToJsonString();
    }

    /// <summary>Answers in the apiVersion kubectl asked in, when it is one this plugin speaks.</summary>
    public static string ApiVersion(string execInfo)
    {
        if (string.IsNullOrWhiteSpace(execInfo)) return DefaultApiVersion;

        try
        {
            var requested = JsonNode.Parse(execInfo)?["apiVersion"]?.GetValue<string>();

            return SupportedApiVersions.Contains(requested) ? requested : DefaultApiVersion;
        }
        catch (JsonException)
        {
            return DefaultApiVersion;
        }
    }
}
