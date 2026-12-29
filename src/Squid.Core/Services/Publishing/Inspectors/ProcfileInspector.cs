using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Parts;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>The commands a <c>Procfile</c> starts the project's processes with (<c>web: gunicorn app</c>). They are recorded, never run.</summary>
public sealed class ProcfileInspector : IPackageInspector
{
    public const int MaxProcesses = 10;

    internal const string FileName = "Procfile";

    private static readonly Regex Process = StackRules.Pattern(@"^\s*(?<name>[A-Za-z0-9_-]{1,40})\s*:\s*(?<command>\S.*)");

    public IReadOnlyCollection<string> FilesToRead => [FileName];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        foreach (var (name, command, line) in ProcessesOf(context)) context.AddFinding(Finding(name, command, line));

        return Task.CompletedTask;
    }

    internal static IEnumerable<(string Name, string Command, int Line)> ProcessesOf(PackageInspectionContext context)
    {
        return context.TextsOf(FileName).SelectMany(f => ManifestReader.Matches(Process, f.Text).Take(MaxProcesses)).Select(m => (m.Match.Groups["name"].Value, m.Match.Groups["command"].Value.TrimEnd(), m.Line));
    }

    // A command that carries a credential is reported without its text.
    private static PackageFinding Finding(string name, string command, int line)
    {
        var usable = StartCommand.CanBeShown(command);

        return new PackageFinding { Key = PackageFindingKeys.Process(name), Value = usable ? command : null, Source = new PackageFindingSource { File = FileName, Line = line }, Confidence = FindingConfidence.High, NeedsPerson = !usable };
    }
}
