using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Actions;

/// <summary>The default trigger policy starts at 1.0.0 and increments the highest numeric version in the Channel, matching manual release numbering.</summary>
internal static class TriggerReleaseVersion
{
    private const string DefaultOctopusNextPatchTemplate =
        "#{Octopus.Version.LastMajor}.#{Octopus.Version.LastMinor}.#{Octopus.Version.NextPatch}";

    internal static async Task<string> AllocateAsync(
        ITriggerActionDataProvider dataProvider, Project project, int channelId, string supplied, CancellationToken ct,
        bool useDefaultReleaseVersioning = false)
    {
        // Serialise explicit versions with automatic trigger allocations too. ReleaseService and the database
        // unique index continue to detect collisions with manual releases written outside this lock.
        await dataProvider.LockReleaseVersionAsync(channelId, ct).ConfigureAwait(false);

        if (supplied != null)
        {
            if (string.IsNullOrWhiteSpace(supplied) || supplied.Length > 349)
                throw new TriggerActionRejectedException("A supplied release version must contain between 1 and 349 characters.");

            return supplied;
        }

        if (!useDefaultReleaseVersioning)
        {
            EnsureDefaultPolicy(project.Json);
            EnsureDefaultPolicy(project.DeploymentSettingsJson);
        }

        var versions = await dataProvider.GetReleaseVersionsAsync(
            project.SpaceId, project.Id, channelId, ct).ConfigureAwait(false);

        return Next(versions);
    }

    internal static void EnsurePolicy(Project project, ProjectTriggerDefinition definition)
    {
        if (project == null || definition == null) return;

        if (definition.ActionType is not (ProjectTriggerActions.CreateRelease or ProjectTriggerActions.DeployNewRelease))
            return;

        if (ReadUseDefaultReleaseVersioning(definition.ConfigurationJson))
            return;

        EnsureDefaultPolicy(project.Json);
        EnsureDefaultPolicy(project.DeploymentSettingsJson);
    }

    internal static bool ReadUseDefaultReleaseVersioning(string configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson)) return false;

        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;

            foreach (var prop in document.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("useDefaultReleaseVersioning", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.True)
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    internal static string Next(IReadOnlyList<string> versions)
    {
        if (versions.Count == 0) return "1.0.0";

        ParsedVersion highest = null;

        foreach (var value in versions)
        {
            if (!TryParseNumeric(value, out var parsed)) continue;

            if (highest == null || CompareVersions(parsed, highest) > 0)
                highest = parsed;
        }

        if (highest == null)
            throw new TriggerActionRejectedException("Automatic release versioning requires at least one numeric release version (such as 1.0.0) in the selected Channel.");

        var existing = new HashSet<string>(versions, StringComparer.OrdinalIgnoreCase);
        var numbers = (long[])highest.Numbers.Clone();

        while (true)
        {
            if (numbers[^1] == long.MaxValue)
                throw new TriggerActionRejectedException("Automatic release versioning cannot increment the last numeric component of this version.");

            numbers[^1]++;
            var candidate = string.Join('.', numbers);

            if (!existing.Contains(candidate))
                return candidate;
        }
    }

    internal static void EnsureDefaultPolicy(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            CheckSettings(root);

            foreach (var property in root.EnumerateObject())
                if (property.Name.Equals("deploymentSettings", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind != JsonValueKind.Null)
                    CheckSettings(property.Value);
        }
        catch (JsonException)
        {
            throw new TriggerActionRejectedException("Cannot read project settings for automatic release versioning.");
        }
    }

    private static void CheckSettings(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
            throw new TriggerActionRejectedException("Cannot determine the project's automatic release versioning policy from its settings.");

        var hasVersioningStrategy = false;
        bool? hasDefaultVersioningStrategy = null;

        foreach (var property in settings.EnumerateObject())
        {
            if (property.Name.Equals("hasVersioningStrategy", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.False)
            {
                hasVersioningStrategy = true;
            }
            else if (property.Name.Equals("hasDefaultVersioningStrategy", StringComparison.OrdinalIgnoreCase))
            {
                hasDefaultVersioningStrategy = property.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
            }
            else if (property.Name.Equals("versioningStrategy", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.Null
                && !IsDefaultVersioningStrategy(property.Value))
            {
                throw new TriggerActionRejectedException("Only default release versioning is supported. This project declares a custom versioning strategy; set \"useDefaultReleaseVersioning\": true in the trigger configuration to explicitly use Squid's default release numbering.");
            }
        }

        if (hasVersioningStrategy && hasDefaultVersioningStrategy != true)
            throw new TriggerActionRejectedException("Only default release versioning is supported. This imported project declares a custom or unknown versioning strategy; set \"useDefaultReleaseVersioning\": true in the trigger configuration to explicitly use Squid's default release numbering.");
    }

    internal static bool IsDefaultVersioningStrategy(JsonElement strategy)
    {
        if (strategy.ValueKind != JsonValueKind.Object) return false;

        foreach (var property in strategy.EnumerateObject())
        {
            if ((property.Name.Equals("donorPackage", StringComparison.OrdinalIgnoreCase)
                 || property.Name.Equals("donorPackageStepId", StringComparison.OrdinalIgnoreCase))
                && !IsEmptyJsonValue(property.Value))
                return false;

            if (property.Name.Equals("template", StringComparison.OrdinalIgnoreCase)
                && !IsEmptyJsonValue(property.Value))
            {
                if (property.Value.ValueKind != JsonValueKind.String) return false;

                var template = property.Value.GetString()?.Trim();
                if (!string.Equals(template, DefaultOctopusNextPatchTemplate, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }

        return true;
    }

    private static bool IsEmptyJsonValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(element.GetString()),
        _ => false
    };

    private static bool TryParseNumeric(string value, out ParsedVersion parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(value)) return false;

        var dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var isPreRelease = dash >= 0;

        var parts = core.Split('.');
        if (parts.Length < 2 || !parts.All(IsPlainNumber)) return false;

        var numbers = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], out numbers[i])) return false;
        }

        parsed = new ParsedVersion(numbers, isPreRelease);
        return true;
    }

    private static int CompareVersions(ParsedVersion left, ParsedVersion right)
    {
        var max = Math.Max(left.Numbers.Length, right.Numbers.Length);

        for (var i = 0; i < max; i++)
        {
            var l = i < left.Numbers.Length ? left.Numbers[i] : 0;
            var r = i < right.Numbers.Length ? right.Numbers[i] : 0;
            var cmp = l.CompareTo(r);
            if (cmp != 0) return cmp;
        }

        if (left.IsPreRelease != right.IsPreRelease)
            return left.IsPreRelease ? -1 : 1;

        return left.Numbers.Length.CompareTo(right.Numbers.Length);
    }

    private static bool IsPlainNumber(string part) => part.Length > 0 && part.Length <= 18 && part.All(char.IsAsciiDigit);

    private sealed record ParsedVersion(long[] Numbers, bool IsPreRelease);
}
