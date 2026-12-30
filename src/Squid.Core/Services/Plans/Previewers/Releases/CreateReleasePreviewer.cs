using System.Text.Json;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Releases;

/// <summary>
/// A release's preview: the release service works out what the request leaves out (the default channel, the next version, each package step's version) as
/// creating the release does, and runs the checks creating it makes before it writes. Each problem is a blocker under a stable code; the preview is the rich
/// content and, one line each, the details a person confirms (every value written through <see cref="PersonText"/>). What it found is stamped: a package
/// version pushed, a release created or a rule changed after the preview makes the apply refuse as drifted rather than store other versions than were shown.
/// A channel or version an earlier operation of the plan gives is not defaulted: it is shown as coming from that operation, and the stamp says so at the
/// preview and at the apply alike. It touches no environment.
/// </summary>
public sealed class CreateReleasePreviewer(IReleaseService releases) : OperationPreviewer<CreateReleaseCommand>, IOperationStateStamper
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    // The preview this scope last made, so stamping the command just previewed does not read the feeds again.
    private (object Command, ReleasePreviewDto Preview) _last;

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(CreateReleaseCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        try
        {
            var release = await PreviewOnceAsync(command, ReferencesOf(preview), ct).ConfigureAwait(false);

            preview.Rich = JsonSerializer.SerializeToElement(release, RichOptions);
            preview.Details.AddRange(DetailsOf(release));
            preview.Blockers.AddRange(release.Problems.Select(BlockerOf));
        }
        catch (CreateReleaseAssertionException ex)
        {
            preview.Blockers.Add(BlockerOf(ex));
        }

        return [];
    }

    // A refusal is part of the state too: a plan previewed while it held cannot be applied once it is gone, and the other way round.
    public async Task<string> StampAsync(object message, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct)
    {
        try
        {
            return StampOf(await PreviewOnceAsync((CreateReleaseCommand)message, references, ct).ConfigureAwait(false));
        }
        catch (CreateReleaseAssertionException ex)
        {
            return $"refused:{BlockerOf(ex).Code}:{ex.Message}";
        }
    }

    /// <summary>
    /// What the apply must find again: the channel, the version, the kind of each problem and each package's chosen version. Names, reasons and messages
    /// (a feed's error text) are left out, so only a change to what would be stored makes the plan drift. A field an earlier operation gives is stamped
    /// as such, at the preview and at the apply alike.
    /// </summary>
    public static string StampOf(ReleasePreviewDto release)
    {
        var channel = release.ChannelFromEarlierOperation ? "ref" : release.ChannelId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var problems = string.Join(",", release.Problems.Select(p => $"{p.Kind}:{p.ActionName}").Order(StringComparer.Ordinal));
        var packages = string.Join(",", release.Packages.Select(p => $"{p.ActionName}/{p.PackageReferenceName}={p.Version}"));

        return $"channel={channel};version={release.VersionSource}:{release.Version};problems={problems};packages={packages};deferred={release.PackagesFromEarlierOperation}";
    }

    // The fields an earlier operation fills, as the plan service reported them: a placeholder there is not a value to work a default out from.
    private static IReadOnlyList<PlanReferenceSite> ReferencesOf(PlanOperationPreviewDto preview) => preview.Deferred.Where(d => d.Code == PlanIssueCodes.UnresolvedReference).Select(d => new PlanReferenceSite(d.Field, null, null)).ToList();

    public static ReleaseDraftOptions OptionsOf(IReadOnlyList<PlanReferenceSite> references) => new()
    {
        ChannelFromEarlierOperation = PlanReferences.IsAbout(references ?? [], nameof(CreateReleaseCommand.ChannelId)),
        VersionFromEarlierOperation = PlanReferences.IsAbout(references ?? [], nameof(CreateReleaseCommand.Version))
    };

    private async Task<ReleasePreviewDto> PreviewOnceAsync(CreateReleaseCommand command, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct)
    {
        if (ReferenceEquals(_last.Command, command)) return _last.Preview;

        var release = await releases.PreviewCreateReleaseAsync(command, OptionsOf(references), ct).ConfigureAwait(false);

        _last = (command, release);

        return release;
    }

    public static PlanIssueDto BlockerOf(ReleasePreviewProblemDto problem) => new() { Code = CodeOf(problem.Kind), Field = problem.Field, Message = problem.Message };

    public static string CodeOf(ReleasePreviewProblemKind kind) => kind switch
    {
        ReleasePreviewProblemKind.VersionRequired => PlanIssueCodes.ReleaseVersionRequired,
        ReleasePreviewProblemKind.PackageVersionNotFound => PlanIssueCodes.PackageVersionNotFound,
        ReleasePreviewProblemKind.FeedUnreachable => PlanIssueCodes.FeedUnreachable,
        ReleasePreviewProblemKind.VersionExists => PlanIssueCodes.ReleaseVersionExists,
        ReleasePreviewProblemKind.ChannelRuleViolation => PlanIssueCodes.ChannelRuleViolation,
        ReleasePreviewProblemKind.PublicValuesNotConfirmed => PlanIssueCodes.PublicValuesNotConfirmed,
        _ => PlanIssueCodes.Rejected
    };

    private static PlanIssueDto BlockerOf(CreateReleaseAssertionException exception) => exception switch
    {
        ReleaseProjectNotFoundException => Issue(PlanIssueCodes.NotFound, nameof(CreateReleaseCommand.ProjectId), exception),
        ReleaseChannelNotFoundException or ReleaseDefaultChannelNotFoundException => Issue(PlanIssueCodes.NotFound, nameof(CreateReleaseCommand.ChannelId), exception),
        _ => Issue(PlanIssueCodes.Rejected, null, exception)
    };

    private static PlanIssueDto Issue(string code, string field, Exception exception) => new() { Code = code, Field = field, Message = exception.Message };

    /// <summary>What creating the release will store, one line each, as a person reads it before confirming; every value is cleaned and cut.</summary>
    public static IEnumerable<string> DetailsOf(ReleasePreviewDto release)
    {
        yield return $"Create release {(string.IsNullOrEmpty(release.Version) ? string.Empty : V(release.Version) + " ")}({VersionWhy(release)}) of project \"{V(release.ProjectName)}\" (#{release.ProjectId})";
        yield return ChannelLine(release);

        foreach (var package in release.Packages) yield return PackageLine(package);

        if (release.PackagesFromEarlierOperation) yield return "Package versions: worked out for that channel when the plan is applied";
    }

    private static string ChannelLine(ReleasePreviewDto release)
    {
        if (release.ChannelFromEarlierOperation) return "Channel: from an earlier operation, known when the plan is applied";

        return $"Channel \"{V(release.ChannelName)}\" (#{release.ChannelId}){(release.ChannelIsProjectDefault ? ", the project's default" : string.Empty)}, lifecycle \"{V(release.LifecycleName)}\"";
    }

    private static string VersionWhy(ReleasePreviewDto release) => release.VersionSource switch
    {
        ReleaseVersionSource.FromEarlierOperation => "from an earlier operation, known when the plan is applied",
        ReleaseVersionSource.NextAfterLatest => $"the next after {V(release.LatestVersion)}",
        ReleaseVersionSource.Missing => "none given or worked out",
        _ => "as given"
    };

    private static string PackageLine(ReleasePreviewPackageDto package)
    {
        var step = package.StepName == null || package.StepName == package.ActionName ? $"\"{V(package.ActionName)}\"" : $"\"{V(package.StepName)}\" / \"{V(package.ActionName)}\"";
        var feed = package.FeedName == null ? $"feed #{package.FeedId}" : $"feed \"{V(package.FeedName)}\"";
        var version = package.Source switch
        {
            ReleasePackageVersionSource.Unresolved => "no version",
            ReleasePackageVersionSource.AtDeployment => "version set when it deploys",
            _ => V(package.Version)
        };

        return $"Step {step}: package {V(package.PackageId ?? package.PackageReferenceName)} {version} from {feed} ({V(package.Reason)})";
    }

    private static string V(string value) => PersonText.Value(value);
}
