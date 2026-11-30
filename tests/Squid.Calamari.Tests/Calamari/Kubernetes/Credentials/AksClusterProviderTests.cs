using System.Net;
using System.Net.Http;
using System.Web;
using Squid.Calamari.Kubernetes.Credentials;
using Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;
using static Squid.Calamari.Tests.Calamari.Kubernetes.Credentials.AksKubeconfigSamples;

namespace Squid.Calamari.Tests.Calamari.Kubernetes.Credentials;

/// <summary>
/// <c>kube-cluster --provider=azure-aks</c> in place of <c>az login</c> + <c>az aks get-credentials</c>: one sign-in for Azure
/// Resource Manager, one List Cluster User Credentials call with that token, the kubeconfig's Entra ID user switched to
/// <c>kube-credential</c>; a local-accounts cluster reported as such; every refusal named. Azure is a <see cref="FakeAws"/>.
/// </summary>
public class AksClusterProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 0, 0, TimeSpan.Zero);

    internal static readonly string[] ClusterArgs = { "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=tenant-1", "--client-id=client-1", "--login=spn", "--resource-manager=https://management.azure.com/", "--subscription-id=sub-1", "--resource-group=rg-1", "--cluster-name=aks-1", "--exec-command=/squid/bin/squid-calamari" };

    // The script's credential file: the request reads the secret from it, and the kubeconfig names it.
    private readonly string _credentialFile = WriteCredentialFile(("AZURE_CLIENT_SECRET", "s3cret"));

    private Dictionary<string, string> Env => new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = _credentialFile };

    internal static string WriteCredentialFile(params (string Name, string Value)[] entries)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kube-cred-test-{Guid.NewGuid():N}");
        File.WriteAllLines(path, entries.Select(e => $"{e.Name}={Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(e.Value))}"));

        return path;
    }

    public void Dispose() => File.Delete(_credentialFile);

    private const string ArmToken = """{"token_type":"Bearer","expires_in":3599,"access_token":"arm-token"}""";

    private async Task<KubeClusterConfig> GetAsync(FakeAws azure, Dictionary<string, string> env = null, string[] args = null)
    {
        var provider = new AksClusterProvider(azure.Client(), new FixedClock(Now));

        return await provider.GetKubeconfigAsync(KubeCredentialRequest.Parse(args ?? ClusterArgs, env ?? Env), CancellationToken.None);
    }

    private static string[] With(params string[] overrides) => ClusterArgs.Where(a => !overrides.Any(o => a.StartsWith(o[..(o.IndexOf('=') + 1)]))).Concat(overrides).ToArray();

    [Fact]
    public async Task EntraIdCluster_SignsInForArm_ListsTheUserCredential_AndSwitchesTheUser()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec()));

        var cluster = await GetAsync(azure);

        azure.Requests.Count.ShouldBe(2);
        var signIn = HttpUtility.ParseQueryString(azure.Requests[0].Body);
        azure.Requests[0].Request.RequestUri!.ToString().ShouldBe("https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token");
        signIn["scope"].ShouldBe("https://management.azure.com/.default");
        signIn["client_secret"].ShouldBe("s3cret");

        var list = azure.Requests[1].Request;
        list.Method.ShouldBe(HttpMethod.Post);
        list.RequestUri!.ToString().ShouldBe("https://management.azure.com/subscriptions/sub-1/resourceGroups/rg-1/providers/Microsoft.ContainerService/managedClusters/aks-1/listClusterUserCredential?api-version=2024-02-01&format=exec");
        list.Headers.Authorization!.ToString().ShouldBe("Bearer arm-token");
        azure.Requests[1].Body.ShouldBeEmpty();

        cluster.SignIn.ShouldBe("microsoft-entra-id");
        cluster.Kubeconfig.ShouldContain("command: \"/squid/bin/squid-calamari\"");
        cluster.Kubeconfig.ShouldContain("- \"--provider=azure-aks\"\n");
        cluster.Kubeconfig.ShouldContain($"- \"--server-id={ServerId}\"");
        cluster.Kubeconfig.ShouldContain($"value: \"{_credentialFile}\"");
        cluster.Kubeconfig.ShouldContain("server: https://aks-dns-abc123.hcp.eastus.azmk8s.io:443");
        cluster.Kubeconfig.ShouldNotContain("s3cret");
        cluster.Kubeconfig.ShouldNotContain("arm-token");
    }

    [Fact]
    public async Task KubeCredentialArgs_InTheKubeconfig_AreTheIdentityThisCommandSignedInAs()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec()));

        var federated = WriteCredentialFile(("AZURE_FEDERATED_TOKEN", "eyJ.fed"));

        try
        {
            await GetAsync(azure, new() { ["SQUID_KUBE_CREDENTIAL_FILE"] = federated }, With("--login=workloadidentity"));
        }
        finally
        {
            File.Delete(federated);
        }

        AksClusterProvider.CredentialArgs(AzureAksIdentity.Parse(KubeCredentialRequest.Parse(With("--login=workloadidentity"), new Dictionary<string, string>()))).ShouldBe(new[] { "kube-credential", "--provider=azure-aks", "--authority-host=https://login.microsoftonline.com/", "--tenant-id=tenant-1", "--client-id=client-1", "--login=workloadidentity" });
        HttpUtility.ParseQueryString(azure.Requests[0].Body)["client_assertion"].ShouldBe("eyJ.fed");
    }

    [Theory]
    [InlineData("https://login.chinacloudapi.cn/", "https://management.chinacloudapi.cn/", "https://login.chinacloudapi.cn/tenant-1/oauth2/v2.0/token", "https://management.chinacloudapi.cn/.default", "https://management.chinacloudapi.cn/subscriptions/")]
    [InlineData("https://login.microsoftonline.us/", "https://management.usgovcloudapi.net/", "https://login.microsoftonline.us/tenant-1/oauth2/v2.0/token", "https://management.usgovcloudapi.net/.default", "https://management.usgovcloudapi.net/subscriptions/")]
    public async Task SovereignCloud_SignsInAndListsInThatCloud(string authority, string resourceManager, string tokenEndpoint, string scope, string armPrefix)
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec()));

        await GetAsync(azure, args: With($"--authority-host={authority}", $"--resource-manager={resourceManager}"));

        azure.Requests[0].Request.RequestUri!.ToString().ShouldBe(tokenEndpoint);
        HttpUtility.ParseQueryString(azure.Requests[0].Body)["scope"].ShouldBe(scope);
        azure.Requests[1].Request.RequestUri!.ToString().ShouldStartWith(armPrefix);
    }

    [Fact]
    public async Task LocalAccountsCluster_IsReportedAsSuch_WithoutAKubeconfig()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(LocalAccounts));

        var cluster = await GetAsync(azure);

        cluster.ShouldBe(new KubeClusterConfig("local-accounts", null));
    }

    [Fact]
    public async Task NamesAreEscapedInTheArmPath()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond(HttpStatusCode.OK, ArmResponse(EntraIdExec()));

        await GetAsync(azure, args: With("--resource-group=rg (prod)", "--cluster-name=aks/1"));

        azure.Requests[1].Request.RequestUri!.AbsoluteUri.ShouldBe("https://management.azure.com/subscriptions/sub-1/resourceGroups/rg%20%28prod%29/providers/Microsoft.ContainerService/managedClusters/aks%2F1/listClusterUserCredential?api-version=2024-02-01&format=exec");
    }

    public static IEnumerable<object[]> ArmRefusals() => new[]
    {
        new object[] { 403, "AuthorizationFailed", "Azure refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': AuthorizationFailed — give application client-1 in tenant tenant-1 a role that allows Microsoft.ContainerService/managedClusters/listClusterUserCredential/action on the cluster, such as 'Azure Kubernetes Service Cluster User Role'." },
        new object[] { 404, "ResourceNotFound", "AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1' was not found: ResourceNotFound — fix the AKS cluster name or resource group on the target." },
        new object[] { 404, "ResourceGroupNotFound", "Resource group 'rg-1' was not found in subscription 'sub-1': ResourceGroupNotFound — fix the AKS resource group on the target." },
        new object[] { 404, "SubscriptionNotFound", "Azure does not know subscription 'sub-1', or application client-1 in tenant tenant-1 has no access to it: SubscriptionNotFound — fix the subscription id on the Azure account." },
        new object[] { 400, "InvalidSubscriptionId", "Azure does not know subscription 'sub-1', or application client-1 in tenant tenant-1 has no access to it: InvalidSubscriptionId — fix the subscription id on the Azure account." },
        new object[] { 401, "InvalidAuthenticationTokenTenant", "Subscription 'sub-1' does not belong to tenant tenant-1: InvalidAuthenticationTokenTenant — fix the tenant or subscription id on the Azure account." },
        new object[] { 409, "OperationNotAllowed", "Azure Resource Manager refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': OperationNotAllowed." }
    };

    [Theory]
    [MemberData(nameof(ArmRefusals))]
    public async Task ArmRefusal_NamesTheFieldToFix_AndKeepsArmsOwnMessage(int status, string code, string explanation)
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond((HttpStatusCode)status, $$$"""{"error":{"code":"{{{code}}}","message":"The detail ARM gave."}}""");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(azure));

        failure.Message.ShouldBe($"{explanation} (Azure Resource Manager said: {code}: The detail ARM gave.)");
    }

    [Theory]
    [InlineData(502, "<html>bad gateway</html>", "Azure Resource Manager refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': HTTP 502. (Azure Resource Manager said: HTTP 502: <html>bad gateway</html>)")]
    [InlineData(200, """{"kubeconfigs":[]}""", "Azure Resource Manager refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': InvalidResponse. (Azure Resource Manager said: InvalidResponse: Azure Resource Manager answered without a kubeconfig (no kubeconfigs[0].value).)")]
    [InlineData(200, """{"kubeconfigs":[{"name":"clusterUser","value":"not base64!"}]}""", "Azure Resource Manager refused to list the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': InvalidResponse. (Azure Resource Manager said: InvalidResponse: Azure Resource Manager answered without a kubeconfig (no kubeconfigs[0].value).)")]
    public async Task UnreadableArmAnswer_IsNamed(int status, string body, string expected)
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Respond((HttpStatusCode)status, body);

        (await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(azure))).Message.ShouldBe(expected);
    }

    [Fact]
    public async Task EntraIdRefusal_StopsBeforeArm()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.BadRequest, """{"error":"invalid_request","error_description":"AADSTS90002: Tenant 'tenant-1' not found."}""");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(azure));

        failure.Message.ShouldBe("Azure does not know this tenant: AADSTS90002 — check the tenant id. (while signing in application client-1 in tenant tenant-1 for https://management.azure.com/.default; Microsoft Entra ID said: AADSTS90002: Tenant 'tenant-1' not found.)");
        azure.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ArmUnreachable_SaysCheckTheNetwork()
    {
        var azure = new FakeAws().Respond(HttpStatusCode.OK, ArmToken).Unreachable("Name or service not known (management.azure.com:443)");

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(azure));

        failure.Message.ShouldBe("Squid could not reach Azure Resource Manager at https://management.azure.com/subscriptions/sub-1/resourceGroups/rg-1/providers/Microsoft.ContainerService/managedClusters/aks-1/listClusterUserCredential?api-version=2024-02-01&format=exec while listing the user credentials of AKS cluster 'aks-1' in resource group 'rg-1' of subscription 'sub-1': Name or service not known (management.azure.com:443). Check that the Squid server can reach Azure (proxy, firewall, DNS).");
    }

    [Theory]
    [InlineData("--resource-manager", "--resource-manager is required.")]
    [InlineData("--subscription-id", "--subscription-id is required.")]
    [InlineData("--resource-group", "--resource-group is required.")]
    [InlineData("--cluster-name", "--cluster-name is required.")]
    [InlineData("--exec-command", "--exec-command is required.")]
    public async Task MissingClusterOption_IsRefusedBeforeCallingAzure(string option, string expected)
    {
        var azure = new FakeAws();

        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(azure, args: ClusterArgs.Where(a => !a.StartsWith(option + "=")).ToArray()));

        failure.Message.ShouldBe(expected);
        azure.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutACredentialFile_IsRefused_BecauseTheKubeconfigMustNameOne()
    {
        var failure = await Should.ThrowAsync<KubeCredentialException>(() => GetAsync(new FakeAws(), new() { ["AZURE_CLIENT_SECRET"] = "s" }));

        failure.Message.ShouldBe("SQUID_KUBE_CREDENTIAL_FILE is not set: kube-cluster names the credential file in the kubeconfig it writes.");
    }

    [Fact]
    public void ApiVersion_IsPinned()
    {
        // A GA version of Microsoft.ContainerService that accepts format=exec; changing it changes the call AKS receives.
        AksManagementClient.ApiVersion.ShouldBe("2024-02-01");
    }
}
