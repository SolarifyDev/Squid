using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>The commands a <c>Procfile</c> starts the project's processes with (<c>web: gunicorn app</c>). They are recorded, never run.</summary>
public sealed class ProcfileInspector : IPackageInspector
{
    public const int MaxProcesses = 10;

    private const string FileName = "Procfile";

    private static readonly Regex Process = StackRules.Pattern(@"^\s*(?<name>[A-Za-z0-9_-]{1,40})\s*:\s*(?<command>\S.*)");

    // Shorter mixes of letters and digits are part of ordinary commands, such as python3.
    private const int TokenLength = 20;

    public IReadOnlyCollection<string> FilesToRead => [FileName];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var file in context.TextsOf(FileName))
            foreach (var (match, line) in ManifestReader.Matches(Process, file.Text).Take(MaxProcesses))
                context.AddFinding(Finding(match.Groups["name"].Value, match.Groups["command"].Value.TrimEnd(), line));

        return Task.CompletedTask;
    }

    // A command that carries a credential is reported without its text.
    private static PackageFinding Finding(string name, string command, int line)
    {
        var usable = command.Length <= PackageInspectionContext.MaxValueLength && !command.Any(char.IsControl) && !MayCarryASecret(command);

        return new PackageFinding { Key = PackageFindingKeys.Process(name), Value = usable ? command : null, Source = new PackageFindingSource { File = FileName, Line = line }, Confidence = FindingConfidence.High, NeedsPerson = !usable };
    }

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
