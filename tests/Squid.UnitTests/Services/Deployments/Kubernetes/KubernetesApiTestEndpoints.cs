using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// A KubernetesApi endpoint context with a resolved Token account, for pipeline tests that
/// dispatch to a KubernetesApi target but do not care how it authenticates. A target without
/// any authentication is rejected by <c>KubernetesApiAuthentication.ResolveMethod</c>.
/// </summary>
public static class KubernetesApiTestEndpoints
{
    public static EndpointContext WithToken(string targetName = "k8s-target")
    {
        var context = new EndpointContext
        {
            TargetName = targetName,
            EndpointJson = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://k8s.example.com:6443", Namespace = "default" })
        };

        context.SetAccountData(AccountType.Token, JsonSerializer.Serialize(new TokenCredentials { Token = "test-token" }), "account 'test' (id 1, Token)");

        return context;
    }
}
