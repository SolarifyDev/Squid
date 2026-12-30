using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Validators.ProjectTriggers;

public sealed class ProjectTriggerWriteCommandValidator : FluentMessageValidator<ProjectTriggerWriteCommand>
{
    public ProjectTriggerWriteCommandValidator()
    {
        RuleFor(c => c.ProjectId)
            .GreaterThan(0)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.ProjectId)))
            .WithMessage("A project ID is required.");
        RuleFor(c => c.Name)
            .Must(name => !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 200)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.Name)))
            .WithMessage("A trigger name of at most 200 characters is required.");
        RuleFor(c => c.TriggerType)
            .Must(type => !string.IsNullOrWhiteSpace(type) && type.Length <= 64)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.TriggerType)))
            .WithMessage("Trigger and action types of at most 64 characters are required.");
        RuleFor(c => c.ActionType)
            .Must(type => !string.IsNullOrWhiteSpace(type) && type.Length <= 64)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.ActionType)))
            .WithMessage("Trigger and action types of at most 64 characters are required.");
        RuleFor(c => c.Configuration)
            .Must(config => config.ValueKind == JsonValueKind.Object)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.Configuration)))
            .WithMessage("A configuration object with schemaVersion 1 is required.");
    }
}

public sealed class UpdateProjectTriggerCommandValidator : FluentMessageValidator<UpdateProjectTriggerCommand>
{
    public UpdateProjectTriggerCommandValidator()
    {
        RuleFor(c => c.TriggerId)
            .GreaterThan(0)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.TriggerId)))
            .WithMessage("A trigger ID is required.");
        RuleFor(c => c.ExpectedRevision)
            .GreaterThanOrEqualTo(1)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.ExpectedRevision)))
            .WithMessage("A positive expected revision is required.");
    }
}

public sealed class ProjectTriggerRevisionCommandValidator : FluentMessageValidator<ProjectTriggerRevisionCommand>
{
    public ProjectTriggerRevisionCommandValidator()
    {
        RuleFor(c => c.ProjectId)
            .GreaterThan(0)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.ProjectId)))
            .WithMessage("A project ID is required.");
        RuleFor(c => c.TriggerId)
            .GreaterThan(0)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.TriggerId)))
            .WithMessage("A trigger ID is required.");
        RuleFor(c => c.ExpectedRevision)
            .GreaterThanOrEqualTo(1)
            .When(c => !PlanReferences.IsDeferred(c, nameof(c.ExpectedRevision)))
            .WithMessage("A positive expected revision is required.");
    }
}

public sealed class GetProjectTriggerRequestValidator : FluentMessageValidator<GetProjectTriggerRequest>
{
    public GetProjectTriggerRequestValidator()
    {
        RuleFor(r => r.ProjectId).GreaterThan(0).WithMessage("A project ID is required.");
        RuleFor(r => r.TriggerId).GreaterThan(0).WithMessage("A trigger ID is required.");
    }
}

public sealed class ProjectTriggerPageRequestValidator : FluentMessageValidator<ProjectTriggerPageRequest>
{
    public ProjectTriggerPageRequestValidator()
    {
        RuleFor(r => r.ProjectId).GreaterThan(0).WithMessage("A project ID is required.");
    }
}

public sealed class GetProjectTriggerHistoryRequestValidator : FluentMessageValidator<GetProjectTriggerHistoryRequest>
{
    public GetProjectTriggerHistoryRequestValidator()
    {
        RuleFor(r => r.TriggerId).GreaterThan(0).WithMessage("A trigger ID is required.");
    }
}

public sealed class GetGitTriggerSourcesRequestValidator : FluentMessageValidator<GetGitTriggerSourcesRequest>
{
    public GetGitTriggerSourcesRequestValidator()
    {
        RuleFor(r => r.ProjectId).GreaterThan(0).WithMessage("A project ID is required.");
        RuleFor(r => r.Take)
            .InclusiveBetween(1, 500)
            .When(r => r.Take.HasValue)
            .WithMessage("Take must be between 1 and 500.");
    }
}
