using FluentValidation;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.BuiltInPackages;

namespace Squid.Core.Validators.BuiltInPackages;

/// <summary>
/// A curl ticket names one exact file: a package id, a size of at least one byte and a SHA-256 as 64 hex characters (either case). A page ticket
/// may leave both out (the page measures the file), but names both or neither.
/// </summary>
public class CreatePackageUploadTicketCommandValidator : FluentMessageValidator<CreatePackageUploadTicketCommand>
{
    public const string Sha256Pattern = "^[0-9a-fA-F]{64}$";

    public CreatePackageUploadTicketCommandValidator()
    {
        RuleFor(c => c.PackageId).NotEmpty();
        RuleFor(c => c.Mode).IsInEnum();
        RuleFor(c => c.SizeBytes).NotNull().GreaterThan(0).When(NamesFile).WithMessage("Give the file's exact size in bytes");
        RuleFor(c => c.Sha256).NotEmpty().Matches(Sha256Pattern).When(NamesFile).WithMessage("Give the file's SHA-256 as 64 hex characters (sha256sum or shasum -a 256 prints it)");
    }

    // Curl always names its file; page mode does when either value is given.
    private static bool NamesFile(CreatePackageUploadTicketCommand command) => command.Mode != PackageUploadMode.Page || command.SizeBytes != null || !string.IsNullOrWhiteSpace(command.Sha256);
}
