using System.Linq.Expressions;
using FluentValidation;

namespace Squid.Core.Validators.Publishing;

/// <summary>What every command that carries a person's word about public values has to hold.</summary>
internal static class ConfirmedPublicNamesRules
{
    public const int MaxNames = 100;

    public static void Add<T>(AbstractValidator<T> validator, Expression<Func<T, List<string>>> names, Func<T, string> sha256)
    {
        var given = names.Compile();

        validator.RuleFor(names).Must(n => n.Count <= MaxNames).When(c => given(c) != null).WithMessage($"Confirm at most {MaxNames} names at once.");
        validator.RuleFor(names).Must(n => n.TrueForAll(IsName)).When(c => given(c) != null).WithMessage("A confirmed name is the name of a variable: letters, digits and underscores.");

        // The names were read off one file. Without saying which, they would count for whatever the version holds by then.
        validator.RuleFor(names).Must((command, n) => n.Count == 0 || sha256(command) != null).When(c => given(c) != null).WithMessage("Say with packageSha256 which file the names were read from.");
    }

    private static bool IsName(string name) => name is { Length: > 0 and <= 200 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
