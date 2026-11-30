namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>What an Azure Resource Manager refusal of List Cluster User Credentials means for the operator: which field to fix.</summary>
public static class AksManagementErrors
{
    public static string Explain(AksManagementException refused, AksClusterOptions cluster, AzureAksIdentity identity) => refused.Code switch
    {
        "AuthorizationFailed" => $"Azure refused to list the user credentials of {cluster.Describe()}: AuthorizationFailed — give {identity.Describe()} a role that allows Microsoft.ContainerService/managedClusters/listClusterUserCredential/action on the cluster, such as 'Azure Kubernetes Service Cluster User Role'.",
        "ResourceNotFound" => $"{cluster.Describe()} was not found: ResourceNotFound — fix the AKS cluster name or resource group on the target.",
        "ResourceGroupNotFound" => $"Resource group '{cluster.ResourceGroup}' was not found in subscription '{cluster.SubscriptionId}': ResourceGroupNotFound — fix the AKS resource group on the target.",
        "SubscriptionNotFound" or "InvalidSubscriptionId" => $"Azure does not know subscription '{cluster.SubscriptionId}', or {identity.Describe()} has no access to it: {refused.Code} — fix the subscription id on the Azure account.",
        "InvalidAuthenticationTokenTenant" => $"Subscription '{cluster.SubscriptionId}' does not belong to tenant {identity.TenantId}: InvalidAuthenticationTokenTenant — fix the tenant or subscription id on the Azure account.",
        _ => $"Azure Resource Manager refused to list the user credentials of {cluster.Describe()}: {refused.Code}."
    };
}
