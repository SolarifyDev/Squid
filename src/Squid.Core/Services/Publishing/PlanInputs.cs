using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>Checks the values the publish request gave against the inputs the plan declared, by the type each declares: no recipe needs anything added here.</summary>
public static class PlanInputs
{
    /// <summary>The longest image reference accepted: the registry's limit on a repository name plus a tag or a digest.</summary>
    public const int MaxImageReferenceLength = 512;

    // The container image reference grammar (distribution/reference): an optional registry host[:port], lowercase path components, then a tag and/or a digest.
    // Nothing else (no quote, backslash, space or #{) can pass, so the value is safe to place in the JSON and YAML a step renders.
    private static readonly Regex KubernetesNamespace = new(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VariableName = new(@"^[A-Za-z_][A-Za-z0-9_]{0,99}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ImageReference = new(@"^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?)*(?::[0-9]+)?/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*(?::[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(?:@[A-Za-z][A-Za-z0-9]*(?:[-_+.][A-Za-z][A-Za-z0-9]*)*:[0-9a-fA-F]{32,})?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>The host port value that leaves the choice to the target: the port the app already answers on there, else a free one. Only publishing with a <see cref="PublishPlacement"/> can store it.</summary>
    public const string AutomaticPort = "auto";

    public const int MaxHttpPathLength = 500;

    // The characters of a path and query (RFC 3986). No quote, space, backslash or #, so it is one word anywhere it is written.
    private static readonly Regex HttpPath = new(@"^/[A-Za-z0-9\-._~!$&()*+,;=:@%/?\[\]]*\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The value of every declared input, trimmed. Throws <see cref="RecipeInputInvalidException"/> for the first one that is missing or of the wrong type.</summary>
    public static Dictionary<string, string> Validate(DeploymentPlan plan, IReadOnlyDictionary<string, string> given)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var input in plan.Inputs)
            values[input.Name] = Validate(input, Lookup(given, input.Name));

        return values;
    }

    /// <summary>
    /// Whether a value says what is stored already. An empty one says the same as none, so nothing is added for an optional input nobody gave.
    /// Not for the folder an app keeps, nor for its database: there it is somebody's answer, and Squid would go on asking.
    /// </summary>
    public static bool SaysTheSame(string variable, string stored, string value)
    {
        if (variable == KeptFilesOfRelease.Variable || variable == KeptFilesOfRelease.DatabaseVariable) return stored == value;

        return (stored ?? string.Empty) == (value ?? string.Empty);
    }

    private static string Lookup(IReadOnlyDictionary<string, string> given, string name)
    {
        if (given == null) return null;

        foreach (var pair in given)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) return pair.Value;

        return null;
    }

    /// <summary>As <see cref="Validate(DeploymentPlan, IReadOnlyDictionary{string, string})"/>, but a host port that was not given, or was given as <see cref="AutomaticPort"/>, is left to the target.</summary>
    public static Dictionary<string, string> ValidateWithAutomaticPort(DeploymentPlan plan, IReadOnlyDictionary<string, string> given)
    {
        var port = Lookup(given, PlanInputNames.HostPort)?.Trim();

        if (!string.IsNullOrEmpty(port) && port != AutomaticPort) return Validate(plan, given);

        var values = Validate(new DeploymentPlan { Inputs = plan.Inputs.Where(i => i.Name != PlanInputNames.HostPort).ToList() }, given);

        values[PlanInputNames.HostPort] = AutomaticPort;

        return values;
    }

    // An optional input left empty is kept empty, so a value given before for the environment is cleared, and the plan's own default applies.
    private static string Validate(PlanInput input, string value)
    {
        if (input.Optional && string.IsNullOrWhiteSpace(value)) return string.Empty;

        return input.Type switch
        {
            PlanInputType.TcpPort => ValidatePort(input, value),
            PlanInputType.ContainerImage => ValidateImage(input, value),
            PlanInputType.KubernetesNamespace => ValidateNamespace(input, value),
            PlanInputType.HttpPath => ValidateHttpPath(input, value),
            PlanInputType.ContainerFolder => ValidateFolder(input, value),
            PlanInputType.DatabaseKind => ValidateDatabase(input, value),
            PlanInputType.VariableName => ValidateVariableName(input, value),
            _ => throw new InvalidOperationException($"The plan declares the input '{input.Name}' with the type {input.Type}, which publishing does not know how to check.")
        };
    }

    private static string ValidatePort(PlanInput input, string value)
    {
        if (int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            return port.ToString(CultureInfo.InvariantCulture);

        throw new RecipeInputInvalidException(input.Name, $"give a TCP port between 1 and 65535 ({input.Description})");
    }

    private static string ValidateNamespace(PlanInput input, string value)
    {
        var name = value?.Trim();

        if (!string.IsNullOrEmpty(name) && KubernetesNamespace.IsMatch(name)) return name;

        throw new RecipeInputInvalidException(input.Name, $"give a Kubernetes namespace: up to 63 lowercase letters, digits and dashes, starting and ending with a letter or digit ({input.Description})");
    }

    private static string ValidateHttpPath(PlanInput input, string value)
    {
        var path = value?.Trim();

        if (!string.IsNullOrEmpty(path) && !path.StartsWith('/')) path = "/" + path;

        if (!string.IsNullOrEmpty(path) && path.Length <= MaxHttpPathLength && HttpPath.IsMatch(path)) return path;

        throw new RecipeInputInvalidException(input.Name, $"give a path such as /healthz ({input.Description})");
    }

    private static string ValidateFolder(PlanInput input, string value)
    {
        var folder = value?.Trim().TrimEnd('/');

        if (KeepFolderRules.ProblemOf(folder) is not { } problem) return folder;

        throw new RecipeInputInvalidException(input.Name, $"{problem} ({input.Description})");
    }

    private static string ValidateDatabase(PlanInput input, string value)
    {
        if (string.Equals(value?.Trim(), AppDatabaseKinds.PostgreSql, StringComparison.OrdinalIgnoreCase)) return AppDatabaseKinds.PostgreSql;

        throw new RecipeInputInvalidException(input.Name, $"give '{AppDatabaseKinds.PostgreSql}', the only kind Squid can make ({input.Description})");
    }

    private static string ValidateVariableName(PlanInput input, string value)
    {
        var name = value?.Trim();

        if (!string.IsNullOrEmpty(name) && VariableName.IsMatch(name)) return name;

        throw new RecipeInputInvalidException(input.Name, $"give the name of a variable: up to 100 letters, digits and underscores, not starting with a digit ({input.Description})");
    }

    private static string ValidateImage(PlanInput input, string value)
    {
        var image = value?.Trim();

        if (!string.IsNullOrEmpty(image) && image.Length <= MaxImageReferenceLength && ImageReference.IsMatch(image)) return image;

        throw new RecipeInputInvalidException(input.Name, $"give a container image reference such as registry.example.com/shop:1.2.0 ({input.Description})");
    }
}
