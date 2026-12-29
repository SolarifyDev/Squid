using Squid.Core.Validators.BuiltInPackages;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Validators.Apps;

/// <summary>Names its file as a ticket of the space's packages does; which package it is for the server works out.</summary>
public class CreateAppUploadTicketCommandValidator : FluentMessageValidator<CreateAppUploadTicketCommand>
{
    public CreateAppUploadTicketCommandValidator()
    {
        CreatePackageUploadTicketCommandValidator.AddFileRules(this);
    }
}
