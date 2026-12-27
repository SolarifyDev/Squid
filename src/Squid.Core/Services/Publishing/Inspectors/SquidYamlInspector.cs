using Squid.Message.Models.Publishing;
using YamlDotNet.Core;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>
/// The author's own say: <c>recipe</c>, <c>run.port</c>, <c>run.command</c> and <c>health.path</c> from <c>squid.yaml</c>, recorded as given. Anything missing is simply
/// absent; a file that is not valid YAML, is not a mapping, or is nested or long past the limits of <see cref="YamlScalars"/> is recorded in <see cref="PackageFactKeys.SquidError"/>, never thrown.
/// </summary>
public sealed class SquidYamlInspector : IPackageInspector
{
    private const string FileName = "squid.yaml";

    private static readonly Dictionary<string, string> Wanted = new(StringComparer.Ordinal)
    {
        ["recipe"] = PackageFactKeys.SquidRecipe,
        ["run.port"] = PackageFactKeys.SquidRunPort,
        ["run.command"] = PackageFactKeys.SquidRunCommand,
        ["health.path"] = PackageFactKeys.SquidHealthPath
    };

    public IReadOnlyCollection<string> FilesToRead { get; } = [FileName];

    public async Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var text = await context.TryReadTextAsync(FileName, ct).ConfigureAwait(false);

        if (text != null) Record(context, text);
    }

    private static void Record(PackageInspectionContext context, string text)
    {
        try
        {
            foreach (var scalar in YamlScalars.Walk(text, FileName).Where(s => !s.InList && !s.IsAlias))
                if (Wanted.TryGetValue(string.Join('.', scalar.Path), out var fact)) context.Set(fact, scalar.Value);
        }
        catch (Exception ex) when (ex is YamlException or YamlLimitException)
        {
            context.Set(PackageFactKeys.SquidError, ex.Message);
        }
    }
}
