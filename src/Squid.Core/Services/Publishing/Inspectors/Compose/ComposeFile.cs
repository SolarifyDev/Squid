using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using YamlDotNet.Core;

namespace Squid.Core.Services.Publishing.Inspectors.Compose;

/// <summary>A service of a Compose file: built from a folder of the package, or run from an image.</summary>
internal sealed class ComposeService(string name, int line)
{
    public string Name { get; } = name;

    public int Line { get; } = line;

    public string Image { get; set; }

    public int ImageLine { get; set; }

    /// <summary>The folder it is built from, as the file writes it, or null when it is not built.</summary>
    public string BuildFolder { get; set; }

    public List<ExampleVariable> Environment { get; } = [];

    /// <summary>Where the service takes variables from that are not read: the file, when it names one, and the line that says so.</summary>
    public List<(string File, int Line)> VariablesElsewhere { get; } = [];
}

/// <summary>What is read of a Compose file: the services, their image or build folder, and the environment variables given to them. Nothing in it is run, followed or filled in.</summary>
internal sealed record ComposeFile(string Path, IReadOnlyList<ComposeService> Services, bool Broken)
{
    public const int MaxServices = 30;

    /// <summary>The most places with variables that were not read which are kept for one service.</summary>
    public const int MaxVariablesElsewhere = 10;

    // ${NAME:-value} or ${NAME-value}, when the value has no variable in it.
    private static readonly Regex Default = StackRules.Pattern(@"\$\{[A-Za-z_][A-Za-z0-9_]*:?-(?<value>[^${}]*)\}");

    /// <summary>The package's Compose file, or null when it has none. A file that cannot be read to its end has the services before that point, and says it is broken.</summary>
    public static ComposeFile Of(PackageInspectionContext context)
    {
        var file = FileMarkerInspector.ComposeFileNames.SelectMany(context.TextsOf).FirstOrDefault();

        return file == null ? null : Read(file);
    }

    private static ComposeFile Read(PackageTextFile file)
    {
        var services = new Dictionary<string, ComposeService>(StringComparer.Ordinal);

        try
        {
            foreach (var scalar in YamlScalars.Walk(file.Text, file.Path).Where(s => s.Path.Count >= (s.IsAlias ? 2 : 3) && s.Path[0] == "services")) Take(services, scalar);
        }
        catch (Exception ex) when (ex is YamlException or YamlLimitException)
        {
            return new ComposeFile(file.Path, services.Values.ToList(), Broken: true);
        }

        return new ComposeFile(file.Path, services.Values.ToList(), Broken: false);
    }

    private static void Take(Dictionary<string, ComposeService> services, YamlScalar scalar)
    {
        var name = scalar.Path[1];

        if (!services.TryGetValue(name, out var service))
        {
            if (services.Count == MaxServices) return;

            services.Add(name, service = new ComposeService(name, scalar.Line));
        }

        switch (string.Join('.', scalar.Path.Skip(2)))
        {
            // An alias that may hold variables: for the whole service, for its environment, or merged into either.
            case "" or "<<" or "environment.<<" or "environment" when scalar.IsAlias:
            case "env_file" or "env_file.path":
                AddElsewhere(service, scalar);
                break;
            case "image":
                service.Image = scalar.Value;
                service.ImageLine = scalar.Line;
                break;
            case "build" or "build.context" when !scalar.InList:
                service.BuildFolder = scalar.Value ?? ".";
                break;
            case "build.dockerfile":
                service.BuildFolder ??= ".";
                break;
            case "environment" when scalar.InList:
                service.Environment.Add(Assignment(scalar));
                break;
            default:
                if (scalar is { InList: false, Path: [_, _, "environment", var variable] }) service.Environment.Add(Variable(variable, scalar.Value, scalar.Line));
                break;
        }
    }

    // "NAME=value", or only "NAME" for one that is handed on from outside.
    private static ExampleVariable Assignment(YamlScalar scalar)
    {
        var parts = scalar.Value.Split('=', 2);

        return Variable(parts[0].Trim(), parts.Length == 2 ? parts[1] : null, scalar.Line);
    }

    // A default the file gives is the value. An empty one says that the app can do without.
    private static ExampleVariable Variable(string name, string value, int line)
    {
        var filled = value == null ? null : Default.Replace(value, match => match.Groups["value"].Value);

        return new ExampleVariable(name, filled, line) { Optional = filled?.Length == 0 && value.Length > 0 };
    }

    private static void AddElsewhere(ComposeService service, YamlScalar scalar)
    {
        if (service.VariablesElsewhere.Count < MaxVariablesElsewhere) service.VariablesElsewhere.Add((scalar.Value, scalar.Line));
    }
}
