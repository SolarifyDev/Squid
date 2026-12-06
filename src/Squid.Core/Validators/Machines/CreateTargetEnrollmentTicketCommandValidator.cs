using FluentValidation;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Validators.Machines;

/// <summary>A ticket names a kind a ticket can enroll, at least one environment, roles an agent can send (no commas: it sends them comma-separated) and a lifetime of 1 to 60 minutes.</summary>
public class CreateTargetEnrollmentTicketCommandValidator : FluentMessageValidator<CreateTargetEnrollmentTicketCommand>
{
    private static readonly string[] OperatingSystems = ["Linux", "Windows"];

    public CreateTargetEnrollmentTicketCommandValidator()
    {
        RuleFor(c => c.SpaceId).GreaterThan(0);
        RuleFor(c => c.Kind).Must(k => TargetEnrollmentKinds.All.Contains(k)).WithMessage($"Kind must be one of: {string.Join(", ", TargetEnrollmentKinds.All.Order())}");
        RuleFor(c => c.EnvironmentIds).NotEmpty().WithMessage("Name at least one environment the target joins");
        RuleForEach(c => c.EnvironmentIds).GreaterThan(0);
        RuleForEach(c => c.Roles).NotEmpty().Must(r => !r.Contains(',')).WithMessage("A role cannot hold a comma");
        RuleFor(c => c.Name).MaximumLength(200);
        RuleFor(c => c.ExpiresInMinutes).InclusiveBetween(1, CreateTargetEnrollmentTicketCommand.MaxExpiresInMinutes).When(c => c.ExpiresInMinutes != null);
        RuleFor(c => c.ListeningPort).InclusiveBetween(1, 65535).When(c => c.ListeningPort != null);
        RuleFor(c => c.OperatingSystem).Must(os => OperatingSystems.Contains(os, StringComparer.OrdinalIgnoreCase)).When(c => !string.IsNullOrWhiteSpace(c.OperatingSystem)).WithMessage("OperatingSystem must be Linux or Windows");
    }
}
