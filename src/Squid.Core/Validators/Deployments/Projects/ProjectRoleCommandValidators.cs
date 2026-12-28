using FluentValidation;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.Core.Validators.Deployments.Projects;

public class AddProjectRolesCommandValidator : FluentMessageValidator<AddProjectRolesCommand>
{
    public const int MaxHolders = 100;

    public AddProjectRolesCommandValidator()
    {
        Include(new ProjectRoleSettingsValidator());
        RuleFor(c => c).Must(c => HoldersOf(c) is > 0 and <= MaxHolders).WithMessage($"Name between 1 and {MaxHolders} people and teams.");
    }

    private static int HoldersOf(AddProjectRolesCommand command) => (command.UserIds?.Count ?? 0) + (command.TeamIds?.Count ?? 0);
}

public class UpdateProjectRoleCommandValidator : FluentMessageValidator<UpdateProjectRoleCommand>
{
    public UpdateProjectRoleCommandValidator()
    {
        Include(new ProjectRoleSettingsValidator());
    }
}

public class ProjectRoleSettingsValidator : AbstractValidator<IProjectRoleSettings>
{
    public ProjectRoleSettingsValidator()
    {
        RuleFor(s => s.UserRoleId).GreaterThan(0);
        RuleFor(s => s.EnvironmentIds).Must((settings, ids) => settings.AllEnvironments != ids is { Count: > 0 }).WithMessage("Name the environments the role counts in, or ask for all environments: one of the two.");
    }
}
