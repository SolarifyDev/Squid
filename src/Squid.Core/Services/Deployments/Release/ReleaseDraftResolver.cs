using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;

namespace Squid.Core.Services.Deployments.Release;

/// <summary>The project and channel a release is created in, and what the request leaves out worked out (<see cref="ReleasePreviewDto"/>). Channel is null when an earlier plan operation gives it.</summary>
public sealed record ReleaseDraft(Persistence.Entities.Deployments.Project Project, Channel Channel, ReleasePreviewDto Preview);

/// <summary>How a release request is worked out, beyond the request itself.</summary>
public sealed record ReleaseDraftOptions
{
    public static readonly ReleaseDraftOptions Default = new();

    /// <summary>Only the package steps of these actions are worked out; every other step is left as the request has it. Null: every step. Publishing passes the actions it owns.</summary>
    public IReadOnlyCollection<string> OnlyActions { get; init; }

    /// <summary>Use the package selections already frozen by the trigger. Leave any unresolved references for deployment.</summary>
    internal bool UseFrozenPackageSelections { get; init; }

    /// <summary>The file publishing asked about before it made the release, by its SHA-256: no other file is taken for confirmed. Null: nobody asked.</summary>
    public string AskedPackageSha256 { get; init; }

    /// <summary>The channel id is a placeholder for an earlier plan operation's result: no default channel, and no version or package worked out from it.</summary>
    public bool ChannelFromEarlierOperation { get; init; }

    /// <summary>The version is a placeholder for an earlier plan operation's result: no version is worked out and none is checked.</summary>
    public bool VersionFromEarlierOperation { get; init; }
}

/// <summary>
/// Works out what a release request leaves out: the project's default channel when none is given; the next version after the channel's latest release
/// when none is given (its last number raised by one, the rule the release form uses); and for every enabled package step the request selects no version
/// for, the version the step names itself, else the highest version its feed holds that parses as a version and the channel's version rules allow
/// (a pre-release only when a rule of the channel names a pre-release tag for the step). A selection the request makes always wins. A step whose own
/// version is a variable expression keeps no selection, as before: the expression is evaluated when it deploys. A historical import keeps exactly
/// what it sends. Refuses a project or channel that is missing or does not belong together; anything else it cannot work out is a problem of the
/// draft, so a preview can list them all and the caller decides whether it refuses.
/// </summary>
public interface IReleaseDraftResolver : IScopedDependency
{
    Task<ReleaseDraft> ResolveAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken ct);
}

public sealed partial class ReleaseDraftResolver(IProjectDataProvider projects, IChannelDataProvider channels, IReleaseDataProvider releases, IDeploymentPackageReferenceService packageReferences, IExternalFeedPackageVersionService feedVersions, IChannelVersionRuleDataProvider ruleData, IChannelVersionRuleValidator rules, IRepository repository) : IReleaseDraftResolver
{
    private Context _ctx;

    public async Task<ReleaseDraft> ResolveAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken ct)
    {
        _ctx = new Context(command, options ?? ReleaseDraftOptions.Default);

        await LoadProjectAsync(ct).ConfigureAwait(false);
        await LoadChannelAsync(ct).ConfigureAwait(false);
        EnsureChannelOfProject();

        await ResolveVersionAsync(ct).ConfigureAwait(false);
        await ResolvePackagesAsync(ct).ConfigureAwait(false);

        return new ReleaseDraft(_ctx.Project, _ctx.Channel, _ctx.Preview);
    }

    /// <summary>
    /// The request with what the draft worked out filled in: its channel and version, and its selections exactly as sent followed by a selection for each
    /// package step it left out that got a version. A request that selects every package stores what it always stored. The request itself is left as it was.
    /// </summary>
    public static CreateReleaseCommand Complete(CreateReleaseCommand command, ReleasePreviewDto preview) => new()
    {
        SpaceId = command.SpaceId,
        ProjectId = command.ProjectId,
        ChannelId = preview.ChannelId,
        Version = preview.Version,
        ReleaseNote = command.ReleaseNote,
        IgnoreChannelRules = command.IgnoreChannelRules,
        SelectedPackages = (command.SelectedPackages ?? []).Concat(preview.Packages.Where(IsWorkedOut).Select(SelectionOf)).ToList(),
        HistoricalCreatedDate = command.HistoricalCreatedDate,
        IsHistoricalImport = command.IsHistoricalImport,
        HistoricalSnapshots = command.HistoricalSnapshots
    };

    private static bool IsWorkedOut(ReleasePreviewPackageDto package) => package.Source is ReleasePackageVersionSource.StepDefault or ReleasePackageVersionSource.LatestInFeed;

    private static CreateReleaseSelectedPackageDto SelectionOf(ReleasePreviewPackageDto package) => new() { ActionName = package.ActionName, PackageReferenceName = package.PackageReferenceName, FeedId = package.FeedId, Version = package.Version };

    // ── Project and channel ─────────────────────────────────────────────────

    private async Task LoadProjectAsync(CancellationToken ct)
    {
        _ctx.Project = await projects.GetProjectByIdAsync(_ctx.Command.ProjectId, ct).ConfigureAwait(false) ?? throw new ReleaseProjectNotFoundException(_ctx.Command.ProjectId);

        _ctx.Preview.ProjectId = _ctx.Project.Id;
        _ctx.Preview.ProjectName = _ctx.Project.Name;
    }

    private async Task LoadChannelAsync(CancellationToken ct)
    {
        _ctx.Preview.ChannelFromEarlierOperation = _ctx.Options.ChannelFromEarlierOperation;

        if (_ctx.Options.ChannelFromEarlierOperation) return;

        var given = _ctx.Command.ChannelId > 0;

        _ctx.Channel = given ? await channels.GetChannelByIdAsync(_ctx.Command.ChannelId, ct).ConfigureAwait(false) : await channels.GetDefaultChannelByProjectIdAsync(_ctx.Project.Id, ct).ConfigureAwait(false);

        if (_ctx.Channel == null) throw given ? new ReleaseChannelNotFoundException(_ctx.Command.ChannelId) : new ReleaseDefaultChannelNotFoundException(_ctx.Project.Id);

        _ctx.Preview.ChannelId = _ctx.Channel.Id;
        _ctx.Preview.ChannelName = _ctx.Channel.Name;
        _ctx.Preview.ChannelIsProjectDefault = !given;
    }

    private void EnsureChannelOfProject()
    {
        if (_ctx.Channel == null) return;

        if (_ctx.Channel.ProjectId != _ctx.Project.Id)
            throw new ReleaseChannelProjectMismatchException(_ctx.Channel.Id, _ctx.Project.Id, _ctx.Channel.ProjectId);

        if (_ctx.Channel.SpaceId != _ctx.Project.SpaceId)
            throw new ReleaseSpaceMismatchException(_ctx.Project.Id, _ctx.Channel.Id, _ctx.Project.SpaceId, _ctx.Channel.SpaceId);
    }

    // ── Version ─────────────────────────────────────────────────────────────

    // A version an earlier operation gives, or one worked out from a channel an earlier operation gives, is only known when the plan is applied.
    private async Task ResolveVersionAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_ctx.Command.Version) || _ctx.Command.IsHistoricalImport)
        {
            SetVersion(_ctx.Command.Version, ReleaseVersionSource.Given);
            return;
        }

        if (_ctx.Options.VersionFromEarlierOperation || _ctx.Channel == null)
        {
            SetVersion(string.Empty, ReleaseVersionSource.FromEarlierOperation);
            return;
        }

        await WorkOutNextVersionAsync(ct).ConfigureAwait(false);
    }

    private async Task WorkOutNextVersionAsync(CancellationToken ct)
    {
        var (_, latest) = await releases.GetReleasesAsync(1, 1, _ctx.Project.Id, _ctx.Channel.Id, ct).ConfigureAwait(false);

        _ctx.Preview.LatestVersion = latest.FirstOrDefault()?.Version;

        var next = ReleaseVersions.NextAfter(_ctx.Preview.LatestVersion);

        SetVersion(next ?? string.Empty, next == null ? ReleaseVersionSource.Missing : ReleaseVersionSource.NextAfterLatest);

        if (next == null) _ctx.Preview.Problems.Add(VersionRequired());
    }

    private void SetVersion(string version, ReleaseVersionSource source)
    {
        _ctx.Preview.Version = version;
        _ctx.Preview.VersionSource = source;
    }

    private ReleasePreviewProblemDto VersionRequired()
    {
        var reason = _ctx.Preview.LatestVersion == null ? "the channel has no release to count on from" : $"the channel's latest release '{_ctx.Preview.LatestVersion}' is not plain numbers to count on from";

        return new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.VersionRequired, Field = nameof(CreateReleaseCommand.Version), Message = $"Give the release a version: {reason}" };
    }

    private sealed class Context(CreateReleaseCommand command, ReleaseDraftOptions options)
    {
        public CreateReleaseCommand Command { get; } = command;
        public ReleaseDraftOptions Options { get; } = options;
        public ReleasePreviewDto Preview { get; } = new();

        public Persistence.Entities.Deployments.Project Project { get; set; }
        public Channel Channel { get; set; }

        public List<ChannelVersionRule> Rules { get; set; }
    }
}
