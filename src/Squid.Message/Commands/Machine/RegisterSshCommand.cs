using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[MessageSummary("Register an SSH target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterSshCommand : ICommand, ISpaceScoped, IMachinePolicyScoped
{
    [ResourceScopeExempt("the registration service refuses a policy of another space than the machine's; with none named the machine gets its space's default policy")]
    public int? MachinePolicyId { get; set; }
    public string MachineName { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public List<string> Roles { get; set; }
    [ResourceScope(ResourceKind.Environment)]
    public List<int> EnvironmentIds { get; set; }

    // Endpoint
    public string Host { get; set; }
    public int Port { get; set; } = 22;
    public string Fingerprint { get; set; }
    public string RemoteWorkingDirectory { get; set; }

    // Proxy
    public SshProxyType ProxyType { get; set; }
    public string ProxyHost { get; set; }
    public int ProxyPort { get; set; }
    public string ProxyUsername { get; set; }
    [SecretField] public string ProxyPassword { get; set; }

    // Resources — must contain one AuthenticationAccount reference (SshKeyPair or UsernamePassword)
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
