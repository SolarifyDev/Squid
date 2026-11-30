namespace Squid.CloudAuth.Azure;

/// <summary>
/// An Azure cloud by the name the Azure CLI gives it (<c>az cloud list</c>): where its applications sign in (the Microsoft
/// Entra ID authority host) and its Azure Resource Manager endpoint.
/// </summary>
public sealed record AzureCloud(string Name, Uri AuthorityHost, Uri ResourceManager)
{
    /// <summary>The OAuth scope of an Azure Resource Manager token: the endpoint followed by <c>/.default</c>.</summary>
    public string ResourceManagerScope => AzureClouds.DefaultScope(ResourceManager);
}

/// <summary>
/// The Azure clouds Squid signs in to natively: the global cloud, Azure China (21Vianet) and Azure US Government, with the
/// hosts the Azure CLI uses for each. Any other cloud (a retired national cloud, a registered Azure Stack cloud) is not
/// found, and callers keep using the Azure CLI for it.
/// </summary>
public static class AzureClouds
{
    public static readonly AzureCloud Public = new("AzureCloud", new Uri("https://login.microsoftonline.com/"), new Uri("https://management.azure.com/"));

    public static readonly AzureCloud China = new("AzureChinaCloud", new Uri("https://login.chinacloudapi.cn/"), new Uri("https://management.chinacloudapi.cn/"));

    public static readonly AzureCloud UsGovernment = new("AzureUSGovernment", new Uri("https://login.microsoftonline.us/"), new Uri("https://management.usgovcloudapi.net/"));

    public static IReadOnlyList<AzureCloud> All { get; } = new[] { Public, China, UsGovernment };

    /// <summary>The <c>.default</c> scope of a resource (every permission granted to the application): its URL followed by <c>/.default</c>.</summary>
    public static string DefaultScope(Uri resource) => resource.AbsoluteUri.TrimEnd('/') + "/.default";

    /// <summary>The cloud with exactly this Azure CLI name, or null.</summary>
    public static AzureCloud Find(string name) => All.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
}
