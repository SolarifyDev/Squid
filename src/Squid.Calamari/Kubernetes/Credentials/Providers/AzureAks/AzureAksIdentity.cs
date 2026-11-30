using Squid.CloudAuth.Azure;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// The Microsoft Entra ID application an AKS credential signs in as: <c>--authority-host</c> (the cloud's sign-in host),
/// <c>--tenant-id</c>, <c>--client-id</c> and <c>--login</c>, kubelogin's name for how it proves itself — <c>spn</c> with the
/// client secret in <c>AZURE_CLIENT_SECRET</c>, <c>workloadidentity</c> with the federated token in <c>AZURE_FEDERATED_TOKEN</c>.
/// The secret is read from the variable the login names and no other, so an unrelated Azure variable in the server's
/// environment can never change who signs in.
/// </summary>
public sealed record AzureAksIdentity(Uri AuthorityHost, string TenantId, string ClientId, string Login)
{
    public const string AuthorityHostOption = "--authority-host";
    public const string TenantIdOption = "--tenant-id";
    public const string ClientIdOption = "--client-id";
    public const string LoginOption = "--login";
    public const string ServerIdOption = "--server-id";

    public const string SecretLogin = "spn";
    public const string FederatedTokenLogin = "workloadidentity";

    public const string ClientSecretVariable = "AZURE_CLIENT_SECRET";
    public const string FederatedTokenVariable = "AZURE_FEDERATED_TOKEN";

    public static AzureAksIdentity Parse(KubeCredentialRequest request)
    {
        var login = Required(request, LoginOption);

        if (login != SecretLogin && login != FederatedTokenLogin)
            throw new KubeCredentialException($"{LoginOption} must be {SecretLogin} (client secret) or {FederatedTokenLogin} (federated token), not '{login}'.");

        return new AzureAksIdentity(ParseAuthorityHost(Required(request, AuthorityHostOption)), Required(request, TenantIdOption), Required(request, ClientIdOption), login);
    }

    /// <summary>The application's credential, from the one variable its login names.</summary>
    public AzureClientCredential Credential(KubeCredentialRequest request) => Login == SecretLogin ? AzureClientCredential.WithSecret(TenantId, ClientId, Secret(request, ClientSecretVariable)) : AzureClientCredential.WithFederatedToken(TenantId, ClientId, Secret(request, FederatedTokenVariable));

    /// <summary>The arguments that name this identity to <c>kube-credential</c>, in the order <see cref="Parse"/> reads them.</summary>
    public IEnumerable<string> Args() => new[] { $"{AuthorityHostOption}={AuthorityHost.AbsoluteUri}", $"{TenantIdOption}={TenantId}", $"{ClientIdOption}={ClientId}", $"{LoginOption}={Login}" };

    public string Describe() => $"application {ClientId} in tenant {TenantId}";

    public static string Required(KubeCredentialRequest request, string option) => NullIfEmpty(request.Option(option)) ?? throw new KubeCredentialException($"{option} is required.");

    private string Secret(KubeCredentialRequest request, string variable) => request.Env(variable) ?? throw new KubeCredentialException($"{LoginOption}={Login} signs in with {variable}, but it was not passed to the credential plugin.");

    private static Uri ParseAuthorityHost(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) ? uri : throw new KubeCredentialException($"{AuthorityHostOption} must be an absolute https URL, not '{value}'.");

    private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
