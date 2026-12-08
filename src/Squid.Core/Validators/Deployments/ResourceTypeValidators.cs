using FluentValidation;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.ExternalFeed;

namespace Squid.Core.Validators.Deployments;

/// <summary>
/// An AI agent's own account or feed create or edit must match its type in the resource type catalog (the type is one of the catalog's, every
/// credential or property is a field of it, a create sends every required one); anyone else's is saved as before, with warnings (the handler).
/// </summary>
public abstract class ResourceTypeValidator<T> : FluentMessageValidator<T> where T : class
{
    protected ResourceTypeValidator(IResourceTypeService resourceTypes)
    {
        RuleFor(m => m).Custom((message, context) => AddFailures(resourceTypes.AgentErrors(message), context));
    }

    private static void AddFailures(IEnumerable<Message.Response.SquidFieldError> errors, ValidationContext<T> context)
    {
        foreach (var error in errors) context.AddFailure(error.Field, error.Message);
    }
}

public class CreateDeploymentAccountCommandValidator(IResourceTypeService resourceTypes) : ResourceTypeValidator<CreateDeploymentAccountCommand>(resourceTypes);

public class UpdateDeploymentAccountCommandValidator(IResourceTypeService resourceTypes) : ResourceTypeValidator<UpdateDeploymentAccountCommand>(resourceTypes);

public class CreateExternalFeedCommandValidator(IResourceTypeService resourceTypes) : ResourceTypeValidator<CreateExternalFeedCommand>(resourceTypes);

public class UpdateExternalFeedCommandValidator(IResourceTypeService resourceTypes) : ResourceTypeValidator<UpdateExternalFeedCommand>(resourceTypes);
