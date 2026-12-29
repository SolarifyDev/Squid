using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.Deployments.Process.Step;

/// <summary>
/// A step's action conditions and script package feeds reference resources in its process's space. Existing action conditions retain
/// their stored references; each kind is looked up once for the whole step.
/// </summary>
public interface IDeploymentStepSpaceReferences : IScopedDependency
{
    /// <summary>Throws <see cref="ReferencesOutsideSpaceException"/> when the actions of a new step of <paramref name="processId"/> name a resource outside the process's space.</summary>
    Task EnsureInProcessSpaceAsync(int processId, IEnumerable<CreateOrUpdateDeploymentActionModel> actions, CancellationToken ct);

    /// <summary>The same for actions written to the existing step <paramref name="stepId"/>; what its actions already store is kept.</summary>
    Task EnsureInStepSpaceAsync(int stepId, IEnumerable<CreateOrUpdateDeploymentActionModel> actions, CancellationToken ct);
}

public sealed class DeploymentStepSpaceReferences(IRepository repository, ISpaceReferenceValidator spaceReferences) : IDeploymentStepSpaceReferences
{
    private sealed record FeedReference(int? ActionId, int? LegacyIndex, ScriptPackageFeed Feed);

    private sealed record StepReferences(List<int> Environments, List<int> Channels, List<FeedReference> ScriptPackageFeeds)
    {
        public static readonly StepReferences None = new([], [], []);

        public bool IsEmpty => Environments.Count == 0 && Channels.Count == 0 && ScriptPackageFeeds.Count == 0;
    }

    public async Task EnsureInProcessSpaceAsync(int processId, IEnumerable<CreateOrUpdateDeploymentActionModel> actions, CancellationToken ct)
    {
        var incoming = ReferencesOf(actions);

        if (incoming.IsEmpty) return;

        var spaceId = await repository.QueryNoTracking<DeploymentProcess>(p => p.Id == processId).Select(p => p.SpaceId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        await EnsureAsync(spaceId, incoming, StepReferences.None, ct).ConfigureAwait(false);
    }

    public async Task EnsureInStepSpaceAsync(int stepId, IEnumerable<CreateOrUpdateDeploymentActionModel> actions, CancellationToken ct)
    {
        var incoming = ReferencesOf(actions);

        if (incoming.IsEmpty) return;

        var spaceId = await StepSpaceAsync(stepId, ct).ConfigureAwait(false);
        var stored = await StoredReferencesAsync(stepId, ct).ConfigureAwait(false);

        if (incoming.ScriptPackageFeeds.Any(f => !f.Feed.RequiresArchiveFeed))
            await ExcludeRetainedFeedsAsync(stepId, incoming.ScriptPackageFeeds, ct).ConfigureAwait(false);

        await EnsureAsync(spaceId, incoming, stored, ct).ConfigureAwait(false);
    }

    // Run-in and skip-in environments are one kind: both are checked in one lookup.
    private static StepReferences ReferencesOf(IEnumerable<CreateOrUpdateDeploymentActionModel> actions)
    {
        var list = (actions ?? []).Where(a => a != null).ToList();

        var hasIds = list.Any(action => action.Id is > 0);
        var scriptPackageFeeds = new List<FeedReference>();
        for (var i = 0; i < list.Count; i++)
        {
            if (RunScriptSourceConfiguration.ValidateAndGetPackageFeed(list[i]) is { } feed)
                scriptPackageFeeds.Add(new FeedReference(list[i].Id, hasIds ? null : i, feed));
        }

        return new StepReferences(
            list.SelectMany(a => (a.Environments ?? []).Concat(a.ExcludedEnvironments ?? [])).ToList(),
            list.SelectMany(a => a.Channels ?? []).ToList(),
            scriptPackageFeeds);
    }

    private async Task ExcludeRetainedFeedsAsync(int stepId, List<FeedReference> feeds, CancellationToken ct)
    {
        // Match UpsertActionsAsync: positional updates only apply when the entire request omits action IDs.
        var actions = await repository.QueryNoTracking<DeploymentAction>(a => a.StepId == stepId)
            .OrderBy(a => a.ActionOrder).Select(a => new { a.Id, a.ActionType }).ToListAsync(ct).ConfigureAwait(false);
        var scriptIds = actions.Where(a => string.Equals(a.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Id).ToList();
        if (scriptIds.Count == 0) return;

        var key = SpecialVariables.Action.PackageFeedId.ToLowerInvariant();
        var properties = await repository.QueryNoTracking<DeploymentActionProperty>(p => scriptIds.Contains(p.ActionId) && p.PropertyName.ToLower() == key)
            .Select(p => new { p.ActionId, p.PropertyValue }).ToListAsync(ct).ConfigureAwait(false);

        // An unused legacy ID may outlive its feed. Activating a package source must still validate the archive feed.
        feeds.RemoveAll(reference =>
        {
            if (reference.Feed.RequiresArchiveFeed) return false;
            var id = reference.LegacyIndex is int index ? actions.ElementAtOrDefault(index)?.Id : reference.ActionId;
            return properties.Any(p => p.ActionId == id && int.TryParse(p.PropertyValue, out var stored) && stored == reference.Feed.FeedId);
        });
    }

    private async Task EnsureAsync(int spaceId, StepReferences incoming, StepReferences stored, CancellationToken ct)
    {
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Environment, incoming.Environments, stored.Environments, ct).ConfigureAwait(false);
        await spaceReferences.EnsureInSpaceAsync(spaceId, ResourceKind.Channel, incoming.Channels, stored.Channels, ct).ConfigureAwait(false);

        if (incoming.ScriptPackageFeeds.Count == 0) return;

        var feedIds = incoming.ScriptPackageFeeds.Select(f => f.Feed.FeedId).Distinct().ToList();
        var feeds = await repository.QueryNoTracking<ExternalFeed>(feed => feedIds.Contains(feed.Id)
                && (feed.SpaceId == spaceId || feed.SpaceId <= 0))
            .Select(feed => new { feed.Id, feed.FeedType }).ToListAsync(ct).ConfigureAwait(false);

        if (feeds.Count != feedIds.Count)
            throw new DeploymentValidationException("A Run Script feed must be available in the deployment process's space.");

        // Only a script that is read out of the archive needs an archive-capable feed; any other source may keep a registry feed it does not read.
        var archiveIds = incoming.ScriptPackageFeeds.Where(f => f.Feed.RequiresArchiveFeed).Select(f => f.Feed.FeedId).ToHashSet();
        var archiveFeeds = feeds.Where(feed => archiveIds.Contains(feed.Id));

        if (archiveFeeds.FirstOrDefault(feed => PackageAcquisitionService.IsUnsupportedPackageFeed(feed.FeedType)) is { } unsupported)
            throw new DeploymentValidationException($"Run Script cannot read a package archive from feed {unsupported.Id} of type '{unsupported.FeedType}'.");
    }

    private Task<int> StepSpaceAsync(int stepId, CancellationToken ct) =>
        (from step in repository.QueryNoTracking<DeploymentStep>(s => s.Id == stepId)
            join process in repository.QueryNoTracking<DeploymentProcess>() on step.ProcessId equals process.Id
            select process.SpaceId).FirstOrDefaultAsync(ct);

    private async Task<StepReferences> StoredReferencesAsync(int stepId, CancellationToken ct)
    {
        var actionIds = repository.QueryNoTracking<DeploymentAction>(a => a.StepId == stepId).Select(a => a.Id);

        var environments = await repository.QueryNoTracking<ActionEnvironment>(e => actionIds.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToListAsync(ct).ConfigureAwait(false);
        var excluded = await repository.QueryNoTracking<ActionExcludedEnvironment>(e => actionIds.Contains(e.ActionId)).Select(e => e.EnvironmentId).ToListAsync(ct).ConfigureAwait(false);
        var channels = await repository.QueryNoTracking<ActionChannel>(c => actionIds.Contains(c.ActionId)).Select(c => c.ChannelId).ToListAsync(ct).ConfigureAwait(false);

        return new StepReferences(environments.Concat(excluded).ToList(), channels, []);
    }
}
