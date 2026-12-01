namespace Squid.Calamari.Host;

/// <summary>The commands kubectl and the Squid server's kubectl-context script call to authenticate to cloud clusters.</summary>
public sealed class KubeCredentialCommandModule : ICommandModule
{
    public IEnumerable<ICommandHandler> CreateHandlers()
    {
        yield return new KubeCredentialCliCommandHandler();
        yield return new KubeDiagnoseCliCommandHandler();
        yield return new KubeClusterCliCommandHandler();
    }
}
