namespace Squid.UnitTests.Support;

/// <summary>
/// Test classes that run the kubectl-context templates under real bash. KubectlContext.sh writes
/// its kubeconfig and credential files (cred-*, client-cert-*, ...) to /tmp and deletes them on
/// exit, and <c>KubernetesApiContextWrappedOnceTests</c> proves that by diffing /tmp before and
/// after its own run. Run in parallel, another class's in-flight files show up in that diff, so
/// every class that executes the templates joins this collection and they run one at a time.
/// Other test classes still run in parallel with it.
/// </summary>
[CollectionDefinition(Name)]
public sealed class KubectlContextScriptCollection
{
    public const string Name = "KubectlContextScripts";
}
