using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.ExternalFeed;

public sealed class ExternalFeedTriggerHandler(
    ITriggerReleasePackageResolver packages,
    IExternalFeedDataProvider feeds,
    IExternalFeedPackageVersionService versions) : IProjectTriggerHandler, IProjectTriggerPollingSource, IProjectTriggerWriteValidator
{
    public string TriggerType => ProjectTriggerTypes.ExternalFeed;
    public string SourceKey => "external-feed";
    public TimeSpan AdditionalReadBudget => TimeSpan.FromSeconds(70);
    public IReadOnlyList<string> ActionTypes => [ProjectTriggerActions.CreateRelease];

    public Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        // Detail must stay cheap and shape-only: a ProjectView reader may not hold FeedView, and a broken sibling step must not hide the trigger.
        var configuration = ReadConfiguration(definition);

        return Task.FromResult(new TriggerResourceScope(configuration.ChannelId));
    }

    public async Task ValidateForWriteAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var configuration = ReadConfiguration(definition);

        try
        {
            await LoadReferencesAsync(definition, configuration, ct).ConfigureAwait(false);
        }
        catch (TriggerActionRejectedException ex)
        {
            // Resource checks belong on write. Preserve the specific reason (for example an unusable Helm OCI feed) as a 400.
            throw new ProjectTriggerConfigurationException(ex.Message);
        }
    }

    public bool HasEquivalentConfiguration(ProjectTriggerDefinition definition, string storedConfiguration)
    {
        Configuration stored;
        try
        {
            stored = ReadConfiguration(definition with { ConfigurationJson = storedConfiguration });
        }
        catch (ArgumentException)
        {
            // An invalid older configuration can be replaced, but its cursor cannot be reused.
            return false;
        }

        var proposed = ReadConfiguration(definition);
        return stored.ChannelId == proposed.ChannelId
            && stored.UseDefaultReleaseVersioning == proposed.UseDefaultReleaseVersioning
            && stored.Sources.Select(s => s.Key).ToHashSet().SetEquals(proposed.Sources.Select(s => s.Key));
    }

    public async Task<TriggerObservation> PollAsync(
        ProjectTriggerDefinition definition, string cursor, DateTimeOffset now, CancellationToken ct)
    {
        var configuration = ReadConfiguration(definition);
        var (references, inputs) = await LoadReferencesAsync(definition, configuration, ct).ConfigureAwait(false);
        var observed = new List<FeedObservation>();
        var listings = await ReadListingsAsync(references, ct).ConfigureAwait(false);

        foreach (var reference in references)
        {
            if (!listings[(reference.FeedId, reference.PackageId)].Completed)
                throw new InvalidOperationException("External feed version listing failed: "
                    + listings[(reference.FeedId, reference.PackageId)].Failure);

            var versions = listings[(reference.FeedId, reference.PackageId)].Versions;
            var version = versions.Where(v => packages.IsAutomaticCandidate(reference.ActionName, v, inputs.Rules))
                .OrderByDescending(v => { FeedVersion.TryParse(v, out var parsed); return parsed; })
                .ThenBy(v => v, StringComparer.Ordinal).FirstOrDefault();
            observed.Add(new FeedObservation
            {
                Identity = Identity(configuration, reference),
                Version = version,
                ActionName = reference.ActionName,
                PackageReferenceName = reference.PackageReferenceName,
                FeedId = reference.FeedId,
                PackageId = reference.PackageId
            });
        }

        return new FeedTriggerObservation(SourceKey, Serialize(observed, configuration.Multiple), now, listings);
    }

    private async Task<Dictionary<(int FeedId, string PackageId), FeedVersionListing>> ReadListingsAsync(
        List<TriggerPackageReference> references, CancellationToken ct)
    {
        // The same feed package can back several containers; fetch it once and bound concurrent registry calls.
        var unique = references
            .GroupBy(r => (r.FeedId, r.PackageId))
            .Select(g => g.First())
            .ToList();
        var listings = new ConcurrentDictionary<(int, string), FeedVersionListing>();
        using var gate = new SemaphoreSlim(4);

        await Task.WhenAll(unique.Select(async reference =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                listings[(reference.FeedId, reference.PackageId)] =
                    await versions.ReadCompleteVersionsAsync(reference.FeedId, reference.PackageId, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        return listings.ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public async Task<TriggerEvaluation> EvaluateAsync(
        ProjectTriggerDefinition definition, TriggerObservation observation, string cursor, CancellationToken ct)
    {
        var configuration = ReadConfiguration(definition);
        var (references, inputs) = await LoadReferencesAsync(definition, configuration, ct).ConfigureAwait(false);
        var observed = ReadObservations(observation.EvidenceJson, configuration.Multiple);
        var expected = references.ToDictionary(r => Identity(configuration, r));

        if (observation.SourceKey != SourceKey || observed == null || observed.Count != expected.Count
            || observed.Any(o => o == null || o.Identity == null || !expected.ContainsKey(o.Identity))
            || observed.Select(o => o.Identity).Distinct(StringComparer.Ordinal).Count() != observed.Count
            || observed.Any(o => o.Version != null && !packages.IsAutomaticCandidate(expected[o.Identity].ActionName, o.Version, inputs.Rules)))
            throw new InvalidOperationException("Invalid external feed observation.");

        var previous = string.IsNullOrEmpty(cursor) ? [] : ReadObservations(cursor, configuration.Multiple) ?? [];
        var next = new List<FeedObservation>();
        var changed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in observed)
        {
            var baseline = previous.FirstOrDefault(p => p.Identity == source.Identity);
            var newer = source.Version != null && baseline != null && IsNewer(source.Version, baseline.Version);
            if (newer) changed.Add(source.Identity);
            next.Add(baseline == null || newer ? source : baseline);
        }

        var nextDueAt = observation.ObservedAt.AddMinutes(1);
        var nextCursor = !configuration.Multiple && changed.Count == 0 && previous.Count == 1
            && previous[0].Identity == observed[0].Identity ? cursor : SerializeCursor(next, configuration.Multiple);

        if (changed.Count == 0)
            return new TriggerEvaluation(nextCursor, [], previous.Count == 0
                ? "External feed baseline established." : "No newer matching package version.", nextDueAt);

        // A missing watched version must not fall back to an unversioned tag during dependency resolution.
        if (observed.Any(o => o.Version == null))
            throw new TriggerActionRejectedException("A watched package has no version allowed by the Channel. The next poll will retry.");

        var plan = new TriggerActionPlan
        {
            ChannelId = configuration.ChannelId,
            SelectedPackages = observed.Select(o =>
            {
                var reference = expected[o.Identity];
                return new CreateReleaseSelectedPackageDto
                {
                    ActionName = reference.ActionName,
                    PackageReferenceName = reference.PackageReferenceName,
                    FeedId = reference.FeedId,
                    Version = o.Version
                };
            }).ToList()
        };
        plan.ExternalFeedChanges = plan.SelectedPackages.Where(p => changed.Contains(Identity(configuration,
            references.Single(r => r.ActionName == p.ActionName && r.PackageReferenceName == p.PackageReferenceName)))).ToList();
        await packages.PrepareAsync(definition, plan, ct, (observation as FeedTriggerObservation)?.Listings).ConfigureAwait(false);
        TriggerPackageReferences.EnsureFingerprint(inputs.References, plan.PackageReferenceFingerprint);
        var evidence = Serialize(observed, configuration.Multiple);
        var tuples = observed.OrderBy(o => o.Identity, StringComparer.Ordinal)
            .Select(o => new[] { o.Identity, o.Version }).ToArray();
        var keyBytes = configuration.Multiple
            ? JsonSerializer.SerializeToUtf8Bytes(tuples)
            : JsonSerializer.SerializeToUtf8Bytes(tuples[0]);
        var key = "external-feed:" + Convert.ToHexString(SHA256.HashData(keyBytes));
        return new TriggerEvaluation(nextCursor, [new TriggerOccurrence(key, evidence, plan)],
            "New external feed package version detected.", nextDueAt);
    }

    public void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson)
    {
        var observations = ReadEvidence(evidenceJson);

        if (observations == null || observations.Count == 0) return;

        model.DiscoveredPackages = observations
            .Where(o => o != null && o.Version != null)
            .OrderBy(o => o.Identity, StringComparer.Ordinal)
            .Select(o => new ProjectTriggerDiscoveredPackageDto
            {
                ActionName = o.ActionName,
                PackageReferenceName = o.PackageReferenceName,
                PackageId = o.PackageId,
                FeedId = o.FeedId,
                Version = o.Version
            })
            .ToList();
    }

    private async Task<(List<TriggerPackageReference> References, TriggerReleaseInputs Inputs)> LoadReferencesAsync(
        ProjectTriggerDefinition definition, Configuration configuration, CancellationToken ct)
    {
        var inputs = await packages.LoadInputsAsync(definition,
            new TriggerActionPlan { ChannelId = configuration.ChannelId }, ct).ConfigureAwait(false);
        var references = new List<TriggerPackageReference>();

        foreach (var source in configuration.Sources)
        {
            var matches = inputs.References.Where(r =>
                string.Equals(r.ActionName, source.ActionName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.PackageReferenceName, source.PackageReferenceName, StringComparison.OrdinalIgnoreCase)).ToList();

            if (matches.Count != 1)
                throw new ProjectTriggerConfigurationException("External feed trigger requires one applicable bound package reference per source in its Channel.");

            var reference = matches[0];
            var feed = await feeds.GetFeedByIdAsync(reference.FeedId, ct).ConfigureAwait(false);
            var helm = !string.IsNullOrWhiteSpace(feed?.FeedType)
                && feed.FeedType.Contains("Helm", StringComparison.OrdinalIgnoreCase);

            // A Helm OCI reference is served by the registry API, not an HTTP index. Reject it while the configuration is written so a
            // user never saves a trigger that can only fail on every poll.
            if (helm && ExternalFeedProbeUri.IsOciChartReference(feed.FeedUri))
                throw new ProjectTriggerConfigurationException(HelmPackageVersionStrategy.HelmOciUnsupported);

            if (feed == null || feed.SpaceId != definition.SpaceId
                || !(DockerRegistryAuthHelper.IsContainerRegistryFeed(feed) || helm)
                || !ExternalFeedProbeUri.TryNormalize(feed.FeedUri, out _))
                throw new ProjectTriggerConfigurationException("External feed trigger requires a Container Registry or Helm feed in the Project's Space.");

            references.Add(reference);
        }

        return (references, inputs);
    }

    private static string Serialize(List<FeedObservation> sources, bool multiple) => multiple
        ? JsonSerializer.Serialize(new FeedObservations
        {
            Sources = sources.OrderBy(s => s.Identity, StringComparer.Ordinal).ToList()
        })
        : JsonSerializer.Serialize(sources[0]);

    private static string SerializeCursor(List<FeedObservation> sources, bool multiple)
    {
        var stripped = sources
            .Select(s => new FeedObservation { Identity = s.Identity, Version = s.Version })
            .OrderBy(s => s.Identity, StringComparer.Ordinal)
            .ToList();

        return multiple
            ? JsonSerializer.Serialize(new FeedObservations { Sources = stripped })
            : JsonSerializer.Serialize(stripped[0]);
    }

    private static List<FeedObservation> ReadObservations(string json, bool multiple)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

        var hasSources = document.RootElement.EnumerateObject()
            .Any(p => string.Equals(p.Name, "Sources", StringComparison.OrdinalIgnoreCase));

        return hasSources
            ? JsonSerializer.Deserialize<FeedObservations>(json)?.Sources
            : JsonSerializer.Deserialize<FeedObservation>(json) is { } source ? [source] : null;
    }

    private static List<FeedObservation> ReadEvidence(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var document = JsonDocument.Parse(json);

            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var multiple = document.RootElement.EnumerateObject()
                .Any(p => string.Equals(p.Name, "Sources", StringComparison.OrdinalIgnoreCase));

            return multiple
                ? JsonSerializer.Deserialize<FeedObservations>(json, options)?.Sources
                : [JsonSerializer.Deserialize<FeedObservation>(json, options)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsNewer(string candidate, string previous)
    {
        if (!FeedVersion.TryParse(candidate, out var next)) return false;
        if (previous == null) return true;
        if (!FeedVersion.TryParse(previous, out var baseline))
            throw new InvalidOperationException("Invalid external feed cursor version.");
        return next.CompareTo(baseline) > 0;
    }

    private static string Identity(Configuration configuration, TriggerPackageReference reference) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            configuration.ChannelId,
            ActionName = reference.ActionName.ToUpperInvariant(),
            PackageReferenceName = reference.PackageReferenceName.ToUpperInvariant(),
            reference.FeedId,
            reference.PackageId
        })));

    private static Configuration ReadConfiguration(ProjectTriggerDefinition definition)
    {
        ProjectTriggerConfiguration.Validate(definition.ConfigurationJson);
        if (definition.TriggerType != ProjectTriggerTypes.ExternalFeed || definition.ActionType != ProjectTriggerActions.CreateRelease)
            throw new ProjectTriggerConfigurationException("External feed triggers support CreateRelease only.");

        using var document = JsonDocument.Parse(definition.ConfigurationJson);
        var root = document.RootElement;
        if (root.EnumerateObject().Any(p => p.Name is not ("schemaVersion" or "channelId" or "actionName" or "packageReferenceName" or "sources" or "useDefaultReleaseVersioning"))
            || !root.TryGetProperty("channelId", out var channel) || channel.ValueKind != JsonValueKind.Number
            || !channel.TryGetInt32(out var channelId) || channelId <= 0)
            throw new ProjectTriggerConfigurationException("External feed configuration requires a valid channelId and package sources.");

        var useDefaultReleaseVersioning = false;
        if (root.TryGetProperty("useDefaultReleaseVersioning", out var useDefaultProp))
        {
            if (useDefaultProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
                throw new ProjectTriggerConfigurationException("useDefaultReleaseVersioning must be a boolean.");

            useDefaultReleaseVersioning = useDefaultProp.ValueKind == JsonValueKind.True;
        }

        var multiple = root.TryGetProperty("sources", out var sources);
        List<Source> bindings;
        if (multiple)
        {
            if (root.TryGetProperty("actionName", out _) || root.TryGetProperty("packageReferenceName", out _)
                || sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() is < 1 or > 100)
                throw new ProjectTriggerConfigurationException("External feed sources requires 1 to 100 entries and cannot be combined with a top-level package binding.");

            bindings = sources.EnumerateArray().Select(s => ReadSource(s, true)).ToList();
        }
        else
        {
            bindings = [ReadSource(root, false)];
        }

        if (bindings.Select(s => s.Key).Distinct().Count() != bindings.Count)
            throw new ProjectTriggerConfigurationException("External feed sources cannot contain duplicate package bindings.");

        return new Configuration(channelId, bindings, multiple, useDefaultReleaseVersioning);
    }

    private static Source ReadSource(JsonElement source, bool nested)
    {
        if (source.ValueKind != JsonValueKind.Object
            || nested && source.EnumerateObject().Any(p => p.Name is not ("actionName" or "packageReferenceName"))
            || !source.TryGetProperty("actionName", out var action) || action.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(action.GetString()) || action.GetString().Length > 200
            || !source.TryGetProperty("packageReferenceName", out var reference) || reference.ValueKind != JsonValueKind.String
            || reference.GetString().Length > 200)
            throw new ProjectTriggerConfigurationException("External feed source requires actionName and packageReferenceName.");

        return new Source(action.GetString(), reference.GetString());
    }

    private sealed record Configuration(int ChannelId, List<Source> Sources, bool Multiple, bool UseDefaultReleaseVersioning = false);
    private sealed record Source(string ActionName, string PackageReferenceName)
    {
        public (string Action, string Reference) Key => (ActionName.ToUpperInvariant(), PackageReferenceName.ToUpperInvariant());
    }

    private sealed record FeedTriggerObservation(
        string SourceKey, string EvidenceJson, DateTimeOffset ObservedAt,
        IReadOnlyDictionary<(int FeedId, string PackageId), FeedVersionListing> Listings)
        : TriggerObservation(SourceKey, EvidenceJson, ObservedAt);

    private sealed class FeedObservation
    {
        public string Identity { get; set; }

        public string Version { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string ActionName { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string PackageReferenceName { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? FeedId { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string PackageId { get; set; }
    }

    private sealed class FeedObservations
    {
        public List<FeedObservation> Sources { get; set; }
    }
}
