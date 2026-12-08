using Squid.CloudAuth.Azure;
using Squid.CloudAuth.Google;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using Squid.Core.Services.DeploymentExecution.Transport;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

public interface IKubernetesApiContextScriptBuilder : IScopedDependency
{
    string WrapWithContext(string userScript, ScriptContext context, string customKubectlPath = null);

    string BuildSetupScript(ScriptContext context, string customKubectlPath = null);
}

public class KubernetesApiContextScriptBuilder : IKubernetesApiContextScriptBuilder
{
    private readonly string _credentialPlugin;
    private readonly string _azureCloudName;
    private readonly bool _gcloudConnectionConfigured;
    private readonly IAtRestSecretProtector _protector;

    // DI supplies the protector so the at-rest proxy password is decrypted before it is baked into the script. Unprotect is
    // read-both: a legacy plaintext row passes through, and without a protector (tests) every value does.
    public KubernetesApiContextScriptBuilder(IAtRestSecretProtector protector) : this(KubernetesApiCredentialPlugin.FindBundled(), KubernetesApiCredentialPlugin.AzureCloudName(Environment.GetEnvironmentVariable), KubernetesApiCredentialPlugin.GcloudConnectionConfigured(Environment.GetEnvironmentVariable), protector) { }

    public KubernetesApiContextScriptBuilder() : this(KubernetesApiCredentialPlugin.FindBundled(), KubernetesApiCredentialPlugin.AzureCloudName(Environment.GetEnvironmentVariable), KubernetesApiCredentialPlugin.GcloudConnectionConfigured(Environment.GetEnvironmentVariable)) { }

    /// <param name="credentialPlugin">The squid-calamari kubectl can run as its credential plugin, or null when the server has none.</param>
    internal KubernetesApiContextScriptBuilder(string credentialPlugin) : this(credentialPlugin, AzureClouds.Public.Name) { }

    /// <param name="azureCloudName">The Azure cloud (Azure CLI name) AKS targets sign in to.</param>
    internal KubernetesApiContextScriptBuilder(string credentialPlugin, string azureCloudName) : this(credentialPlugin, azureCloudName, gcloudConnectionConfigured: false) { }

    /// <param name="gcloudConnectionConfigured">The server's environment tunes gcloud's connection, so GKE targets keep gcloud.</param>
    internal KubernetesApiContextScriptBuilder(string credentialPlugin, string azureCloudName, bool gcloudConnectionConfigured, IAtRestSecretProtector protector = null)
    {
        _protector = protector;
        _credentialPlugin = credentialPlugin;
        _azureCloudName = azureCloudName;
        _gcloudConnectionConfigured = gcloudConnectionConfigured;
    }

    public string WrapWithContext(string userScript, ScriptContext context, string customKubectlPath = null)
    {
        var syntax = context?.Syntax ?? Message.Models.Deployments.Execution.ScriptSyntax.Bash;
        var isBash = syntax == Message.Models.Deployments.Execution.ScriptSyntax.Bash;
        var templateName = isBash ? "KubectlContext.sh" : "KubectlContext.ps1";
        var template = UtilService.GetEmbeddedScriptContent(templateName);

        var populated = PopulateTemplate(template, context, customKubectlPath, new PluginChoice(_credentialPlugin, _azureCloudName, _gcloudConnectionConfigured));

        return populated.Replace("{{UserScript}}", userScript ?? string.Empty, StringComparison.Ordinal);
    }

    public string BuildSetupScript(ScriptContext context, string customKubectlPath = null)
    {
        var template = UtilService.GetEmbeddedScriptContent("KubectlContextSetup.sh");

        return PopulateTemplate(template, context, customKubectlPath, new PluginChoice(_credentialPlugin, _azureCloudName, _gcloudConnectionConfigured));
    }

    private string PopulateTemplate(string template, ScriptContext context, string customKubectlPath, PluginChoice plugin)
    {
        var endpoint = EndpointVariableFactory.TryDeserialize<KubernetesApiEndpointDto>(context?.Endpoint?.EndpointJson);

        if (_protector != null) EndpointSecretFields.Unprotect(endpoint, _protector);

        var providerConfig = endpoint != null
            ? KubernetesApiEndpointProviderConfigConverter.Deserialize(endpoint.ProviderType, endpoint.ProviderConfig)
            : null;

        var awsEks = providerConfig as KubernetesApiAwsEksConfig;
        var azureAks = providerConfig as KubernetesApiAzureAksConfig;
        var gcpGke = providerConfig as KubernetesApiGcpGkeConfig;
        var proxy = endpoint?.Proxy;

        var clusterCert = context?.Endpoint?.GetCertificate(EndpointResourceType.ClusterCertificate) ?? string.Empty;

        var accountData = context?.Endpoint?.GetAccountData();

        var creds = accountData != null
            ? DeploymentAccountCredentialsConverter.Deserialize(accountData.AuthenticationAccountType, accountData.CredentialsJson)
            : null;

        var tokenCreds = creds as TokenCredentials;
        var upCreds = creds as UsernamePasswordCredentials;
        var certCreds = creds as ClientCertificateCredentials;
        var awsCreds = creds as AwsCredentials;
        var awsRoleCreds = creds as AwsRoleCredentials;
        var azureCreds = creds as AzureServicePrincipalCredentials;
        var azureOidcCreds = creds as AzureOidcCredentials;
        var gcpCreds = creds as GcpCredentials;
        var awsOidcCreds = creds as AwsOidcCredentials;

        string B64(string value) => ShellEscapeHelper.Base64Encode(value ?? string.Empty);

        var authMethod = KubernetesApiAuthentication.ResolveMethod(endpoint, context?.Endpoint);
        var awsRegion = KubernetesApiAuthentication.ResolveAwsRegion(awsEks?.Region, endpoint?.ClusterUrl);
        var azureCloud = AzureClouds.Find(plugin.AzureCloudName);
        var credentialPluginForTarget = KubernetesApiCredentialPlugin.ForAws(authMethod, awsRegion.Region, plugin.Path) ?? KubernetesApiCredentialPlugin.ForAzure(authMethod, plugin.AzureCloudName, azureAks?.UseAdminCredentials == true, plugin.Path) ?? KubernetesApiCredentialPlugin.ForGoogle(authMethod, gcpCreds?.JsonKey, plugin.GcloudConnectionConfigured, plugin.Path);

        return template
            .Replace("{{KubectlExe}}", B64(customKubectlPath), StringComparison.Ordinal)
            .Replace("{{TargetName}}", B64(context?.Endpoint?.TargetName), StringComparison.Ordinal)
            .Replace("{{AuthIdentity}}", B64(KubernetesApiAuthentication.DescribeCredentials(authMethod, context?.Endpoint)), StringComparison.Ordinal)
            .Replace("{{PodServiceAccountDirectory}}", B64(KubernetesApiAuthentication.PodServiceAccountDirectory), StringComparison.Ordinal)
            .Replace("{{ClusterUrl}}", B64(endpoint?.ClusterUrl), StringComparison.Ordinal)
            .Replace("{{AccountType}}", B64(authMethod), StringComparison.Ordinal)
            .Replace("{{SkipTlsVerification}}", B64(endpoint?.SkipTlsVerification ?? KubernetesBooleanValues.False), StringComparison.Ordinal)
            .Replace("{{Namespace}}", B64(ResolveNamespace(context, endpoint)), StringComparison.Ordinal)
            .Replace("{{ClusterCertificate}}", B64(clusterCert), StringComparison.Ordinal)
            // Token
            .Replace("{{Token}}", B64(tokenCreds?.Token), StringComparison.Ordinal)
            // UsernamePassword
            .Replace("{{Username}}", B64(upCreds?.Username), StringComparison.Ordinal)
            .Replace("{{Password}}", B64(upCreds?.Password), StringComparison.Ordinal)
            // ClientCertificate
            .Replace("{{ClientCertificateData}}", B64(certCreds?.ClientCertificateData), StringComparison.Ordinal)
            .Replace("{{ClientCertificateKeyData}}", B64(certCreds?.ClientCertificateKeyData), StringComparison.Ordinal)
            // AWS static + role
            .Replace("{{AccessKey}}", B64(awsCreds?.AccessKey ?? awsRoleCreds?.AccessKey), StringComparison.Ordinal)
            .Replace("{{SecretKey}}", B64(awsCreds?.SecretKey ?? awsRoleCreds?.SecretKey), StringComparison.Ordinal)
            .Replace("{{AwsClusterName}}", B64(awsEks?.ClusterName), StringComparison.Ordinal)
            .Replace("{{AwsRegion}}", B64(awsRegion.Region), StringComparison.Ordinal)
            .Replace("{{AwsRegionNote}}", B64(awsRegion.Note), StringComparison.Ordinal)
            .Replace("{{AwsAssumeRoleArn}}", B64(awsRoleCreds?.RoleArn), StringComparison.Ordinal)
            .Replace("{{AwsAssumeRoleSessionDuration}}", B64(awsRoleCreds?.SessionDuration), StringComparison.Ordinal)
            .Replace("{{AwsAssumeRoleExternalId}}", B64(awsRoleCreds?.ExternalId), StringComparison.Ordinal)
            // AWS OIDC
            .Replace("{{AwsRoleArn}}", B64(awsOidcCreds?.RoleArn), StringComparison.Ordinal)
            .Replace("{{AwsWebIdentityToken}}", B64(awsOidcCreds?.WebIdentityToken), StringComparison.Ordinal)
            // AWS endpoint-level
            .Replace("{{AwsUseInstanceRole}}", B64(awsEks?.UseInstanceRole == true ? "True" : ""), StringComparison.Ordinal)
            .Replace("{{AwsEndpointAssumeRoleArn}}", B64(awsEks?.AssumeRoleArn), StringComparison.Ordinal)
            .Replace("{{AwsEndpointAssumeRoleSessionDuration}}", B64(awsEks?.AssumeRoleSessionDuration), StringComparison.Ordinal)
            .Replace("{{AwsEndpointAssumeRoleExternalId}}", B64(awsEks?.AssumeRoleExternalId), StringComparison.Ordinal)
            .Replace("{{KubeCredentialPlugin}}", B64(credentialPluginForTarget), StringComparison.Ordinal)
            // Azure
            .Replace("{{AzureClientId}}", B64(azureCreds?.ClientId ?? azureOidcCreds?.ClientId), StringComparison.Ordinal)
            .Replace("{{AzureTenantId}}", B64(azureCreds?.TenantId ?? azureOidcCreds?.TenantId), StringComparison.Ordinal)
            .Replace("{{AzureKey}}", B64(azureCreds?.Key), StringComparison.Ordinal)
            .Replace("{{AzureSubscriptionId}}", B64(azureCreds?.SubscriptionNumber ?? azureOidcCreds?.SubscriptionNumber), StringComparison.Ordinal)
            .Replace("{{AzureOidcToken}}", B64(azureOidcCreds?.Jwt), StringComparison.Ordinal)
            .Replace("{{AksClusterName}}", B64(azureAks?.ClusterName), StringComparison.Ordinal)
            .Replace("{{AksClusterResourceGroup}}", B64(azureAks?.ResourceGroup), StringComparison.Ordinal)
            .Replace("{{AzureAuthorityHost}}", B64(azureCloud?.AuthorityHost.AbsoluteUri), StringComparison.Ordinal)
            .Replace("{{AzureResourceManager}}", B64(azureCloud?.ResourceManager.AbsoluteUri), StringComparison.Ordinal)
            .Replace("{{AksUseAdminCredentials}}", B64(azureAks?.UseAdminCredentials == true ? "True" : ""), StringComparison.Ordinal)
            // GCP
            .Replace("{{GcpJsonKey}}", B64(gcpCreds?.JsonKey), StringComparison.Ordinal)
            .Replace("{{GkeClusterName}}", B64(gcpGke?.ClusterName), StringComparison.Ordinal)
            .Replace("{{GkeProject}}", B64(gcpGke?.Project), StringComparison.Ordinal)
            .Replace("{{GkeZone}}", B64(gcpGke?.Zone), StringComparison.Ordinal)
            .Replace("{{GkeRegion}}", B64(gcpGke?.Region), StringComparison.Ordinal)
            .Replace("{{GkeUseClusterInternalIp}}", B64(gcpGke?.UseClusterInternalIp ?? KubernetesBooleanValues.False), StringComparison.Ordinal)
            .Replace("{{GkeContainerApi}}", B64(GoogleEndpoints.ContainerApi), StringComparison.Ordinal)
            // Proxy
            .Replace("{{ProxyHost}}", B64(proxy?.Host), StringComparison.Ordinal)
            .Replace("{{ProxyPort}}", B64(proxy?.Port), StringComparison.Ordinal)
            .Replace("{{ProxyUsername}}", B64(proxy?.Username), StringComparison.Ordinal)
            .Replace("{{ProxyPassword}}", B64(proxy?.Password), StringComparison.Ordinal);
    }

    /// <summary>The server's squid-calamari (or null) and the cloud settings that decide, per target, whether it signs in.</summary>
    private sealed record PluginChoice(string Path, string AzureCloudName, bool GcloudConnectionConfigured);

    private static string ResolveNamespace(ScriptContext context, KubernetesApiEndpointDto endpoint)
    {
        if (!string.IsNullOrWhiteSpace(context?.Namespace))
            return context.Namespace;

        if (context?.ActionProperties != null && context.ActionProperties.Count > 0)
            return KubernetesPropertyParser.GetNamespace(context.ActionProperties);

        return endpoint?.Namespace ?? KubernetesDefaultValues.Namespace;
    }
}
