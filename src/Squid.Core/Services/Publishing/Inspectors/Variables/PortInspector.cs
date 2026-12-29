using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Variables;

/// <summary>Whether the project's own files name the variable <c>PORT</c>, recorded as <see cref="PackageFactKeys.PortNamed"/>. Only an app that does is given one: another may use the name for something else, or not expect it.</summary>
public sealed class PortInspector : IPackageInspector
{
    internal const string Name = "PORT";

    // Files with commands: Dockerfiles, and what starts the app. In a Compose file ${PORT} is a port of the host, so only the variables it gives the app count there.
    private static readonly string[] FilesWithCommands = [.. VariableRules.Dockerfiles, ProcfileInspector.FileName, "package.json"];

    // $PORT and ${PORT:-3000}, PORT=3000, and ENV PORT 3000. Not API_PORT, and not $PORTAL.
    private static readonly Regex Named = StackRules.Pattern(@"\$\{?PORT(?:[^A-Za-z0-9_]|\z)|(?:^|[^A-Za-z0-9_$])PORT=|^\s*(?i:ENV)\s+PORT\s");
    private static readonly Regex Comment = StackRules.Pattern(@"^\s*#");

    public IReadOnlyCollection<string> FilesToRead { get; } = [.. FilesWithCommands, .. VariablesInspector.FilesWithVariables];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        if (IsInACommand(context) || IsAVariable(context)) context.SetTrue(PackageFactKeys.PortNamed);

        return Task.CompletedTask;
    }

    private static bool IsInACommand(PackageInspectionContext context) => FilesWithCommands.SelectMany(context.TextsOf).Any(f => IsNamedIn(f.Text));

    /// <summary>Whether a command in the text, such as a Dockerfile's, reads or sets the variable.</summary>
    internal static bool IsNamedIn(string text) => ManifestReader.Matches(Named, text, Comment).Any();

    private static bool IsAVariable(PackageInspectionContext context) => VariablesInspector.Sources(context).SelectMany(s => s.Entries).Any(e => e.Name == Name);
}
