using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Deployments.Process;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;

namespace Squid.Core.Services.Deployments.Release;

public sealed partial class ReleaseDraftResolver
{
    // ── Packages ────────────────────────────────────────────────────────────

    // A historical import keeps exactly its selections. A channel an earlier operation gives leaves the packages to the apply, which knows it. Every
    // other request gets one entry per enabled package step in scope, then its selections that name no such step.
    private async Task ResolvePackagesAsync(CancellationToken ct)
    {
        var selections = _ctx.Command.SelectedPackages ?? [];

        if (_ctx.Command.IsHistoricalImport || _ctx.Channel == null)
        {
            _ctx.Preview.Packages.AddRange(selections.Select(s => Selected(s, null)));
            _ctx.Preview.PackagesFromEarlierOperation = _ctx.Channel == null && !_ctx.Command.IsHistoricalImport;
            return;
        }

        var references = (await packageReferences.GetPackageReferencesAsync(_ctx.Project.Id, _ctx.Channel.Id, ct).ConfigureAwait(false)).Where(IsInScope).ToList();

        // Check both stored references and request selections before querying any package versions or persisting a selection.
        var feedIds = references.Select(reference => reference.FeedId).Concat(selections.Select(selection => selection.FeedId))
            .Where(id => id > 0).Distinct().ToList();
        var spaceId = _ctx.Project.SpaceId;

        if (feedIds.Count > 0 && await repository.QueryNoTracking<ExternalFeed>()
                .AnyAsync(feed => feedIds.Contains(feed.Id) && feed.SpaceId > 0 && feed.SpaceId != spaceId, ct).ConfigureAwait(false))
            throw new DeploymentValidationException("A selected or referenced package feed is not available in the project's space.");

        foreach (var reference in references)
        {
            var matching = selections.Where(selection => Matches(selection, reference)).ToList();
            var selected = matching.FirstOrDefault(selection => selection.FeedId == reference.FeedId)
                ?? matching.FirstOrDefault(selection => references.Count(candidate => Matches(selection, candidate)) == 1);

            _ctx.Preview.Packages.Add(await ResolvePackageAsync(reference, selected, ct).ConfigureAwait(false));
        }

        _ctx.Preview.Packages.AddRange(selections.Where(s => !references.Any(r => Matches(s, r))).Select(s => Selected(s, null)));
    }

    // A disabled step does not deploy, and a step outside OnlyActions is left as the request has it.
    private bool IsInScope(PackageReferenceDto reference) => !reference.StepIsDisabled && (_ctx.Options.OnlyActions == null || _ctx.Options.OnlyActions.Contains(reference.ActionName, StringComparer.OrdinalIgnoreCase));

    private async Task<ReleasePreviewPackageDto> ResolvePackageAsync(PackageReferenceDto reference, CreateReleaseSelectedPackageDto selected, CancellationToken ct)
    {
        if (selected != null) return Selected(selected, reference);

        if (IsVariableExpression(reference.DefaultVersion)) return Resolved(reference, string.Empty, ReleasePackageVersionSource.AtDeployment, $"the step's version is the expression {reference.DefaultVersion}, evaluated when it deploys");

        if (!string.IsNullOrWhiteSpace(reference.DefaultVersion)) return Resolved(reference, reference.DefaultVersion, ReleasePackageVersionSource.StepDefault, "the step names this version itself");

        return await LatestAllowedAsync(reference, ct).ConfigureAwait(false);
    }

    private static bool IsVariableExpression(string version) => version != null && version.Contains("#{", StringComparison.Ordinal);

    // As the release form sends it: the reference's name, or its package id when it has no name of its own.
    private static bool Matches(CreateReleaseSelectedPackageDto selection, PackageReferenceDto reference)
    {
        if (!string.Equals(selection.ActionName, reference.ActionName, StringComparison.OrdinalIgnoreCase)) return false;

        return string.Equals(selection.PackageReferenceName, reference.PackageReferenceName, StringComparison.OrdinalIgnoreCase) || string.Equals(selection.PackageReferenceName, reference.PackageId, StringComparison.OrdinalIgnoreCase);
    }

    // ── The latest version a feed holds ─────────────────────────────────────

    private async Task<ReleasePreviewPackageDto> LatestAllowedAsync(PackageReferenceDto reference, CancellationToken ct)
    {
        var (listing, unreachable) = await ReadFeedAsync(reference, ct).ConfigureAwait(false);

        if (unreachable != null) return Unresolved(reference, ReleasePreviewProblemKind.FeedUnreachable, $"feed {Name(reference)} could not be read: {unreachable}");

        var versioned = listing.Versions.Where(v => FeedVersion.TryParse(v, out _)).ToList();

        if (versioned.Count == 0) return Unresolved(reference, ReleasePreviewProblemKind.PackageVersionNotFound, NoVersionReason(reference, listing.Versions));

        var channelRules = await RulesAsync(ct).ConfigureAwait(false);
        var candidates = Candidates(reference, versioned, channelRules);
        var allowed = candidates.FirstOrDefault(v => rules.Validate(channelRules, [new SelectedPackageInfo(reference.ActionName, v)]).Count == 0);

        if (allowed != null) return Resolved(reference, allowed, ReleasePackageVersionSource.LatestInFeed, LatestReason(candidates, allowed));

        return Unresolved(reference, ReleasePreviewProblemKind.PackageVersionNotFound, $"none of the {versioned.Count} versions feed {Name(reference)} holds is allowed (pre-releases are left out unless a channel rule names a pre-release tag for the step)");
    }

    // A listing that stopped part way (an HTTP error on a later page) is no list to take the latest from: the feed counts as unreachable.
    private async Task<(FeedVersionListing Listing, string Unreachable)> ReadFeedAsync(PackageReferenceDto reference, CancellationToken ct)
    {
        try
        {
            var listing = await feedVersions.ReadAllVersionsAsync(reference.FeedId, reference.PackageId, ct).ConfigureAwait(false);

            return (listing, listing.Failure);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Could not list the versions of package {PackageId} in feed {FeedId} for a release of project {ProjectId}", reference.PackageId, reference.FeedId, _ctx.Project.Id);

            return (null, ex.Message);
        }
    }

    // A pre-release is a candidate only when a rule of the channel names a pre-release tag for the step; the rule then decides which tags match.
    private static List<string> Candidates(PackageReferenceDto reference, List<string> versioned, List<ChannelVersionRule> channelRules)
    {
        var preReleaseAllowed = ChannelVersionRuleValidator.FindApplicableRules(channelRules, reference.ActionName).Any(r => !string.IsNullOrWhiteSpace(r.PreReleaseTag));

        return versioned.Where(v => preReleaseAllowed || !IsPreRelease(v)).ToList();
    }

    private static bool IsPreRelease(string version) => FeedVersion.TryParse(version, out var parsed) && parsed.IsPreRelease;

    // Read once, and only when a version is looked up in a feed. Rules the request may ignore (and the project lets it) do not narrow the choice; a refused
    // ignore is reported when the release is checked.
    private async Task<List<ChannelVersionRule>> RulesAsync(CancellationToken ct)
    {
        if (_ctx.Command.IgnoreChannelRules && _ctx.Project.AllowIgnoreChannelRules) return [];

        return _ctx.Rules ??= await ruleData.GetRulesByChannelIdAsync(_ctx.Channel.Id, ct).ConfigureAwait(false);
    }

    private static string NoVersionReason(PackageReferenceDto reference, List<string> listed)
    {
        if (listed.Count == 0) return $"feed {Name(reference)} holds no version of it";

        return $"feed {Name(reference)} holds no versioned tags of it, only {string.Join(", ", listed.Take(5))}{(listed.Count > 5 ? ", …" : string.Empty)}";
    }

    private static string LatestReason(List<string> candidates, string allowed) => allowed == candidates[0] ? "the latest version in the feed" : $"the latest version in the feed the channel allows (the latest is {candidates[0]})";

    private static string Name(PackageReferenceDto reference) => string.IsNullOrWhiteSpace(reference.FeedName) ? $"#{reference.FeedId}" : $"'{reference.FeedName}' (#{reference.FeedId})";

    // ── Building the entries ────────────────────────────────────────────────

    private static ReleasePreviewPackageDto Selected(CreateReleaseSelectedPackageDto selection, PackageReferenceDto reference) => new()
    {
        StepName = reference?.StepName,
        ActionName = selection.ActionName,
        PackageReferenceName = selection.PackageReferenceName,
        PackageId = reference?.PackageId,
        FeedId = selection.FeedId,
        FeedName = reference?.FeedId == selection.FeedId ? reference.FeedName : null,
        Version = selection.Version,
        Source = ReleasePackageVersionSource.Selected,
        Reason = "selected in the request"
    };

    private static ReleasePreviewPackageDto Resolved(PackageReferenceDto reference, string version, ReleasePackageVersionSource source, string reason) => new()
    {
        StepName = reference.StepName,
        ActionName = reference.ActionName,
        PackageReferenceName = PackageReferenceNameOf(reference),
        PackageId = reference.PackageId,
        FeedId = reference.FeedId,
        FeedName = reference.FeedName,
        Version = version,
        Source = source,
        Reason = reason
    };

    private ReleasePreviewPackageDto Unresolved(PackageReferenceDto reference, ReleasePreviewProblemKind kind, string why)
    {
        var package = Resolved(reference, string.Empty, ReleasePackageVersionSource.Unresolved, why);

        _ctx.Preview.Problems.Add(new ReleasePreviewProblemDto { Kind = kind, Field = nameof(CreateReleaseCommand.SelectedPackages), ActionName = reference.ActionName, Message = $"No version for package {package.PackageId} of step '{reference.ActionName}': {why}; select one in selectedPackages" });

        return package;
    }

    // The name the release form stores a selection under: the reference's own name, or its package id when it has none.
    private static string PackageReferenceNameOf(PackageReferenceDto reference) => string.IsNullOrWhiteSpace(reference.PackageReferenceName) ? reference.PackageId : reference.PackageReferenceName;
}
