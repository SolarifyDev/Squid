using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Response;

namespace Squid.Message.Commands.Machine;

[RequiresPermission(Permission.MachineCreate)]
[MessageSummary("Register an OpenClaw target.")]
[ChangeRisk(ChangeRisk.High)]
public class RegisterOpenClawCommand : ICommand, ISpaceScoped, IMachinePolicyScoped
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
    public string BaseUrl { get; set; }

    // Inline tokens (optional — fallback when no account)
    [SecretField] public string InlineGatewayToken { get; set; }
    [SecretField] public string InlineHooksToken { get; set; }

    // Resources — optional (AuthenticationAccount for OpenClawGateway)
    public List<EndpointResourceReference> ResourceReferences { get; set; }
}
