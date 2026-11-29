using FluentValidation;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Validation;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Validators.Machines;

public class RegisterKubernetesApiCommandValidator : FluentMessageValidator<RegisterKubernetesApiCommand>
{
    public RegisterKubernetesApiCommandValidator()
    {
        RuleFor(c => c.ClusterUrl).NotEmpty()
            .When(c => !KubernetesApiAuthentication.ProviderSuppliesClusterUrl(c.ProviderType));
        RuleFor(c => c.ResourceReferences).NotNull()
            .Must(r => r != null && r.Count > 0)
            .When(c => !KubernetesApiTargetRules.AuthenticatesWithoutAccount(MachineRegistrationService.BuildKubernetesApiEndpoint(c)))
            .WithMessage("At least one resource reference is required");
    }
}
