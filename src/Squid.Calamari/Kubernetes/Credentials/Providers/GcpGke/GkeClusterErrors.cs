namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>What a Kubernetes Engine API refusal of clusters.get means for the operator: which field or permission to fix.</summary>
public static class GkeClusterErrors
{
    public static string Explain(GkeApiException refused, GkeClusterOptions cluster, GoogleServiceAccount account) => refused.Code switch
    {
        "NOT_FOUND" => $"{cluster.Describe()} was not found: NOT_FOUND — fix the GKE cluster name, project, zone or region on the target.",
        "PERMISSION_DENIED" when refused.Reason == "SERVICE_DISABLED" => $"The Kubernetes Engine API is not enabled in project '{cluster.Project}': SERVICE_DISABLED — enable container.googleapis.com in the project, or fix the GKE project on the target.",
        "PERMISSION_DENIED" => $"Google refused {account.Describe()} access to {cluster.Describe()}: PERMISSION_DENIED — give it a role with container.clusters.get on the project, such as 'Kubernetes Engine Cluster Viewer' (roles/container.clusterViewer), or fix the GKE project on the target.",
        "UNAUTHENTICATED" => $"The Kubernetes Engine API did not accept the access token of {account.Describe()}: UNAUTHENTICATED.",
        _ => $"The Kubernetes Engine API refused to describe {cluster.Describe()}: {refused.Code}."
    };
}
