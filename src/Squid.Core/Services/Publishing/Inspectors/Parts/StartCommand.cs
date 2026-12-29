using Squid.Core.Services.Publishing.Inspectors.Variables;

namespace Squid.Core.Services.Publishing.Inspectors.Parts;

/// <summary>Commands a project's files start something with. One that may carry a credential is never kept.</summary>
internal static class StartCommand
{
    // Shorter mixes of letters and digits are part of ordinary commands, such as python3.
    private const int TokenLength = 20;

    public static bool CanBeShown(string command) => command.Length <= PackageInspectionContext.MaxValueLength && !command.Any(char.IsControl) && !MayCarryASecret(command);

    private static bool MayCarryASecret(string command) => VariableRules.SecretValue.IsMatch(command) || command.Split([' ', '\t', '"', '\''], StringSplitOptions.RemoveEmptyEntries).Any(part => NamesASecret(part) || part.Split('=').Any(LooksLikeASecret));

    // --password hunter2, --api-key=…, or an assignment before the command.
    private static bool NamesASecret(string part) => (part[0] == '-' || part.Contains('=')) && VariableName.WordsOf(part.Split('=')[0]).Any(VariableRules.SecretWord.IsMatch);

    // A known token, a user with a password that has a digit in it (main:app is how Python servers name an app), or a long mix of letters and digits.
    private static bool LooksLikeASecret(string text)
    {
        if (VariableRules.SecretValue.IsMatch(text)) return true;

        if (text.IndexOfAny(['/', '.', '$']) >= 0) return false;

        return text.Split(':') is [_, var password] ? IsMixed(password) : text.Length >= TokenLength && IsMixed(text);
    }

    private static bool IsMixed(string text) => text.Any(char.IsAsciiLetter) && text.Any(char.IsAsciiDigit);
}
