using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>The first TCP port the Dockerfile's <c>EXPOSE</c> lines announce (<c>8080</c>, <c>8080/tcp</c>, the start of <c>8000-8010</c>), recorded as <see cref="PackageFactKeys.DockerfileExposePort"/>. Absent when there is none. A Dockerfile in a folder is only reported, as <see cref="PackageFindingKeys.Dockerfile"/>.</summary>
public sealed class DockerfileInspector : IPackageInspector
{
    private static readonly Regex ExposeLine = new(@"^\s*EXPOSE\s+(?<ports>.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex TcpPort = new(@"^(?<port>\d{1,5})(-\d{1,5})?(/tcp)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string InAnyFolder = "*/Dockerfile";

    public IReadOnlyCollection<string> FilesToRead => ["Dockerfile", InAnyFolder];

    public async Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var text = await context.TryReadTextAsync("Dockerfile", ct).ConfigureAwait(false);

        var port = text == null ? null : FirstExposedPort(text);

        if (port != null) context.Set(PackageFactKeys.DockerfileExposePort, port);

        RecordOthers(context);
    }

    private static void RecordOthers(PackageInspectionContext context)
    {
        var others = context.TextsOf(InAnyFolder).Where(f => f.Path != "Dockerfile").ToList();

        // With one at the root, or a single other one, there is nothing to choose.
        var choice = others.Count > 1 && !context.HasFile("Dockerfile");

        foreach (var file in others) context.AddFinding(new PackageFinding { Key = PackageFindingKeys.Dockerfile, Value = PackageInspectionContext.Cap(file.Path), Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file.Path) }, Confidence = FindingConfidence.High, NeedsPerson = choice });
    }

    internal static string FirstExposedPort(string dockerfile)
    {
        var tokens = ExposeLine.Matches(dockerfile).SelectMany(m => m.Groups["ports"].Value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));

        foreach (var token in tokens)
        {
            var match = TcpPort.Match(token);

            if (match.Success && IsPort(match.Groups["port"].Value)) return match.Groups["port"].Value;
        }

        return null;
    }

    private static bool IsPort(string text) => int.Parse(text, CultureInfo.InvariantCulture) is >= 1 and <= 65535;
}
