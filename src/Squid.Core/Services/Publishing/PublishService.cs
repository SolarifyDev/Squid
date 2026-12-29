using System.Globalization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

public interface IPublishService : IScopedDependency
{
    /// <summary>
    /// Publishes one stored version of a built-in package as an app: chooses the recipe, renders its plan, applies it to the package's project, creates the release that selects
    /// this version and starts the deployment. Publishing the same package again reuses the project; a version published twice (or promoted to another environment) reuses its release, which keeps the process it was made with.
    /// </summary>
    Task<PublishPackageResponseData> PublishAsync(PublishPackageCommand command, CancellationToken ct);

    /// <summary>
    /// As <see cref="PublishAsync(PublishPackageCommand, CancellationToken)"/>, but the deployment is limited to the targets the placement names, and a host port the command does not give is left to the target.
    /// </summary>
    Task<PublishPackageResponseData> PublishAsync(PublishPackageCommand command, PublishPlacement placement, CancellationToken ct);

    /// <summary>
    /// What <see cref="PublishAsync(PublishPackageCommand, CancellationToken)"/> would do for the same command, found by the same checks without writing anything: the recipe, the project it uses or creates and
    /// what happens to its process, the steps, the inputs, the release and the deployment. Throws what publishing would throw for the same reasons.
    /// </summary>
    Task<PublishPreviewDto> PreviewAsync(PublishPackageCommand command, CancellationToken ct);
}

public sealed partial class PublishService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IBuiltInPackageVersionLock versions, IDeployRecipeRegistry registry, IDeploymentPlanApplier applier, IReleaseDataProvider releaseData, IReleaseService releases, IDeploymentService deployments, IPublishedProjectDataProvider publishedProjects, IPublisherOwnership ownership, IAppVariableService appVariables, IPublicValueGuard publicValues, IOwnStepsGuard ownSteps, IKeptFolderGuard keptFolder, AppDatabases databases, PublishPreviewReaders readers) : IPublishService
{
    private PublishContext _ctx;

    public Task<PublishPackageResponseData> PublishAsync(PublishPackageCommand command, CancellationToken ct) => PublishAsync(command, null, ct);

    public async Task<PublishPackageResponseData> PublishAsync(PublishPackageCommand command, PublishPlacement placement, CancellationToken ct)
    {
        _ctx = new PublishContext { Command = command, Placement = placement, TargetRoles = NormalizeRoles(command.TargetRoles) };

        await publishedProjects.RunInTransactionAsync(PrepareAsync, ct).ConfigureAwait(false);
        await StartDeploymentAsync(ct).ConfigureAwait(false);

        return BuildResponse();
    }

    // Everything that writes, in one transaction under a lock on (space, package): when any step refuses, nothing is kept, so retrying the same request meets the same state.
    // The deployment itself is created after the commit: creating it queues a background job, which must not be able to run before the rows it reads are committed.
    private async Task PrepareAsync(CancellationToken ct)
    {
        await publishedProjects.LockPackageAsync(_ctx.Command.SpaceId.GetValueOrDefault(), _ctx.Command.PackageId, ct).ConfigureAwait(false);
        await LoadFeedAsync(ct).ConfigureAwait(false);
        await HoldVersionAsync(ct).ConfigureAwait(false);
        await LoadPackageAsync(ct).ConfigureAwait(false);
        await LoadProjectAsync(ct).ConfigureAwait(false);
        await FindReleaseOfThisVersionAsync(ct).ConfigureAwait(false);
        await ChoosePartsAsync(ct).ConfigureAwait(false);
        await ChooseKeptFolderAsync(isPreview: false, ct).ConfigureAwait(false);
        await ChooseDatabaseAsync(isPreview: false, ct).ConfigureAwait(false);
        SelectRecipe();
        EnsureRecipeRunsParts();
        EnsureRecipeKeepsFiles();
        EnsureRecipeMakesDatabase();
        await EnsureRecipeRunsOnTargetsAsync(ct).ConfigureAwait(false);
        await PlanVariablesAsync(ct).ConfigureAwait(false);
        await RenderPlanAsync(ct).ConfigureAwait(false);
        ValidateInputs();
        await LookForReleaseAsync(ct).ConfigureAwait(false);
        await DecideAboutStepsAsync(isPreview: false, ct).ConfigureAwait(false);
        await EnsurePackageScriptsAreAgreedAsync(ct).ConfigureAwait(false);
        await ConfirmPublicValuesAsync(ct).ConfigureAwait(false);
        await ApplyPlanAsync(ct).ConfigureAwait(false);
        await LeaveScriptsOutOfKeptStepsAsync(ct).ConfigureAwait(false);
        await GiveNewAppToItsPublisherAsync(ct).ConfigureAwait(false);
        await StoreVariablesAsync(ct).ConfigureAwait(false);
        await StoreDatabasePasswordAsync(ct).ConfigureAwait(false);
        await EnsureReleaseAsync(ct).ConfigureAwait(false);
        await EnsureDeployableAsync(ct).ConfigureAwait(false);
        await EnsureNothingNewerAsync(ct).ConfigureAwait(false);
    }

    // Last, so that as little time as possible is left for somebody else's deployment to come between. Refused, everything above is undone.
    private async Task EnsureNothingNewerAsync(CancellationToken ct)
    {
        if (_ctx.Placement?.SeenDeploymentId is not { } seen) return;

        var newer = await publishedProjects.FindVersionDeployedAfterAsync(_ctx.Applied.ProjectId, seen, ct).ConfigureAwait(false);

        if (newer != null) throw new AppPublishedMeanwhileException(newer);
    }

    private async Task LoadFeedAsync(CancellationToken ct)
    {
        _ctx.FeedId = (await feeds.GetAsync(_ctx.Command.SpaceId.GetValueOrDefault(), ct).ConfigureAwait(false)).Id;
    }

    // Before the version is read, so nobody deletes or overwrites it between here and the commit of the release that selects it.
    private Task HoldVersionAsync(CancellationToken ct)
    {
        return versions.HoldAsync([new ReleaseSelectedPackage { FeedId = _ctx.FeedId, PackageReferenceName = _ctx.Command.PackageId ?? string.Empty, Version = _ctx.Command.Version ?? string.Empty }], ct);
    }

    private async Task LoadPackageAsync(CancellationToken ct)
    {
        var package = await packages.GetAsync(_ctx.FeedId, _ctx.Command.PackageId ?? string.Empty, _ctx.Command.Version ?? string.Empty, ct).ConfigureAwait(false);

        _ctx.Package = package ?? throw new BuiltInPackageNotFoundException(_ctx.FeedId, _ctx.Command.PackageId, _ctx.Command.Version);

        if (package.BlobDeletedDate != null)
            throw new BuiltInPackageNoLongerStoredException(package.PackageId, package.Version);

        if ((_ctx.Placement?.PackageSha256 ?? _ctx.Command.PackageSha256) is { } chosen && !string.Equals(chosen, package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PublishPackageReplacedException(package.PackageId, package.Version);

        _ctx.Facts = PackageFactsJson.Deserialize(package.Facts) ?? throw new PublishFactsMissingException(package.PackageId, package.Version);
    }

    // The app this package is already; null for a new one.
    private async Task LoadProjectAsync(CancellationToken ct)
    {
        _ctx.Project = await publishedProjects.FindByPackageAsync(_ctx.Package.SpaceId, _ctx.Package.PackageId, ct).ConfigureAwait(false);
    }

    private void SelectRecipe()
    {
        var selection = registry.Select(_ctx.Facts);
        var requested = _ctx.Command.RecipeKind;

        if (!string.IsNullOrWhiteSpace(requested))
        {
            _ctx.Recipe = registry.Find(requested) ?? throw new PublishRecipeUnknownException(requested.Trim(), selection.ValidKinds);
            return;
        }

        if (selection.UnknownRecipe != null)
            throw new PublishRecipeUnknownException(selection.UnknownRecipe, selection.ValidKinds);

        _ctx.Recipe = RecipeOfApp.Choose(registry, _ctx.Facts, _ctx.Project, _ctx.Parts != null) ?? throw new PublishNoRecipeFitsException(_ctx.Package.PackageId, _ctx.Package.Version, selection.ValidKinds);
    }

    // A recipe whose steps run on none of the target kinds the publish deploys to could only fail when it runs: refused before anything is written, naming a
    // recipe that fits the package and runs there. With no enabled target of the roles, the later checks say so as they always did.
    private async Task EnsureRecipeRunsOnTargetsAsync(CancellationToken ct)
    {
        var machines = await readers.Machines.GetMachinesByFilterAsync([_ctx.Command.EnvironmentId], _ctx.TargetRoles.ToHashSet(StringComparer.OrdinalIgnoreCase), ct).ConfigureAwait(false);
        var placed = machines.Where(m => m.SpaceId == _ctx.Package.SpaceId && IsPlacedOn(m.Id)).ToList();
        var found = placed.Select(m => TargetKinds.Of(m.Endpoint)).OfType<ActionTargetKind>().Distinct().Order().ToList();

        EnsureFilesAreOnOneServer(placed);
        EnsureDatabaseIsOnOneServer(placed);

        if (found.Count == 0 || RunsOn(_ctx.Recipe, found)) return;

        var alternative = registry.Select(_ctx.Facts).Candidates.Select(c => registry.Find(c.Kind)).FirstOrDefault(r => RunsOn(r, found));

        throw new PublishRecipeTargetMismatchException(_ctx.Recipe.Kind, _ctx.Recipe.Declaration.TargetKinds, found, _ctx.Command.EnvironmentId, alternative?.Kind);
    }

    private bool IsPlacedOn(int machineId) => _ctx.Placement is not { MachineIds.Count: > 0 } placement || placement.MachineIds.Contains(machineId);

    private static bool RunsOn(IDeployRecipe recipe, IReadOnlyCollection<ActionTargetKind> kinds) => recipe.Declaration.TargetKinds.Any(kinds.Contains);

    private async Task PlanVariablesAsync(CancellationToken ct)
    {
        var project = _ctx.Project;
        var projectGroupId = _ctx.Command.ProjectGroupId ?? await publishedProjects.FirstProjectGroupIdAsync(_ctx.Package.SpaceId, ct).ConfigureAwait(false);
        var willOwnIt = project == null && _ctx.Command.Variables is { Count: > 0 } && GivesNewAppToItsPublisher && await ownership.WillOwnAsync(_ctx.Package.SpaceId, projectGroupId, _ctx.Command.EnvironmentId, ct).ConfigureAwait(false);
        var target = new PublishTarget(_ctx.Command.EnvironmentId, projectGroupId, willOwnIt) { Parts = PartNames(_ctx.Parts), PartsElsewhere = _ctx.ExistingRelease == null ? [] : PartNames(_ctx.PartsBefore), NewParts = PartNames(_ctx.Parts).Except(PartNames(_ctx.PartsBefore)).ToList(), Database = new DatabaseConnectionChange(_ctx.ConnectionBefore, ConnectionNow()) };

        _ctx.Variables = await appVariables.PlanAsync(project, _ctx.Package.SpaceId, target, _ctx.Command.Variables, ct).ConfigureAwait(false);

        if (_ctx.Variables.HasAnyInEnvironment && !_ctx.Recipe.Declaration.PassesVariables)
            throw new RecipeInputInvalidException(AppVariableService.Field, $"the recipe '{_ctx.Recipe.Kind}' cannot give an app variables, and this one has some. Remove them, or choose a recipe that runs it in a container of its own");
    }

    private async Task StoreVariablesAsync(CancellationToken ct)
    {
        _ctx.VariablesChanged = await appVariables.ApplyAsync(_ctx.Applied.VariableSetId, _ctx.Command.EnvironmentId, _ctx.Variables, ct).ConfigureAwait(false);
    }

    private async Task RenderPlanAsync(CancellationToken ct)
    {
        var context = new RecipeRenderContext { PackageId = _ctx.Package.PackageId, Facts = _ctx.Facts, TargetRoles = _ctx.TargetRoles, GivenInputs = _ctx.Inputs, PassesVariables = _ctx.Variables.HasAny, KeepsFiles = _ctx.KeepsFiles, HasDatabase = _ctx.HasDatabase, Parts = _ctx.Parts };

        _ctx.Plan = await _ctx.Recipe.RenderAsync(context, ct).ConfigureAwait(false);
    }

    private void ValidateInputs()
    {
        _ctx.InputValues = OnlyWhatWasDecided(_ctx.Placement == null ? PlanInputs.Validate(_ctx.Plan, _ctx.Inputs) : PlanInputs.ValidateWithAutomaticPort(_ctx.Plan, _ctx.Inputs));
    }

    // The version is held since before it was loaded, so what is looked at here is the file that is published.
    private async Task ConfirmPublicValuesAsync(CancellationToken ct)
    {
        if (_ctx.Plan.Build == null) return;

        var review = await publicValues.ReviewAsync(_ctx.Package, ct).ConfigureAwait(false);

        await publicValues.StoreAsync(publicValues.Confirm(review, _ctx.Command.ConfirmedPublicNames), ct).ConfigureAwait(false);
    }

    private async Task ApplyPlanAsync(CancellationToken ct)
    {
        _ctx.Applied = await applier.ApplyAsync(BuildApplication(), ct).ConfigureAwait(false);
    }

    // Only the Apps page and its API place a publish themselves; a package published any other way is a project like every other, and whoever made it gets no role with it.
    private bool GivesNewAppToItsPublisher => _ctx.Placement != null;

    private async Task GiveNewAppToItsPublisherAsync(CancellationToken ct)
    {
        if (!GivesNewAppToItsPublisher || !_ctx.Applied.ProjectCreated) return;

        await ownership.GiveAsync(_ctx.Applied.ProjectId, ct).ConfigureAwait(false);
    }

    private PlanApplication BuildApplication()
    {
        return new PlanApplication
        {
            SpaceId = _ctx.Package.SpaceId,
            FeedId = _ctx.FeedId,
            EnvironmentId = _ctx.Command.EnvironmentId,
            PackageId = _ctx.Package.PackageId,
            PackageVersion = _ctx.ReleaseIsWithout == null ? _ctx.Package.Version : null,
            RecipeKind = _ctx.Recipe.Kind,
            ProjectId = _ctx.Placement?.ProjectId,
            ProjectName = _ctx.Command.ProjectName,
            ProjectGroupId = _ctx.Command.ProjectGroupId,
            LifecycleId = _ctx.Command.LifecycleId,
            Plan = _ctx.Plan,
            RebuildSteps = _ctx.PackageScripts != null || _ctx.StepsDecision?.Replaces == true,
            KeepSteps = KeepsSteps,
            ChangedSteps = _ctx.StepsDecision?.Open,
            Parts = _ctx.Parts,
            InputValues = _ctx.InputValues
        };
    }

    private async Task EnsureReleaseAsync(CancellationToken ct)
    {
        var applied = _ctx.Applied;
        var existing = await releaseData.GetReleaseByVersionAsync(applied.ProjectId, applied.ChannelId, _ctx.Package.Version, ct).ConfigureAwait(false);

        if (existing != null && _ctx.ExistingRelease == null) await LookForReleaseMadeMeanwhileAsync(existing, ct).ConfigureAwait(false);

        await EnsureReleaseHasWhatIsAskedAsync(ct).ConfigureAwait(false);

        if (existing != null && RefreshesRelease(applied.InputsChanged || _ctx.VariablesChanged))
            await releases.UpdateReleaseVariableAsync(new UpdateReleaseVariableCommand { SpaceId = _ctx.Package.SpaceId, ReleaseId = existing.Id }, ct).ConfigureAwait(false);

        _ctx.ReleaseId = existing?.Id ?? await CreateReleaseAsync(ct).ConfigureAwait(false);
    }

    // Also with nothing changed here: a value corrected on the Variables page is meant for the next publish, whichever version it is. A release may also still name a folder the app kept before.
    private bool RefreshesRelease(bool changed) => changed || _ctx.Variables.HasAnyInEnvironment || _ctx.FolderBefore != null || _ctx.DatabaseBefore != null;

    // The checks a deployment makes when it is created (the lifecycle lets this release go to the environment, the roles have targets), made before the commit so a refusal keeps nothing.
    private async Task EnsureDeployableAsync(CancellationToken ct)
    {
        var preview = await deployments.PreviewDeploymentAsync(new DeploymentRequestPayload { ReleaseId = _ctx.ReleaseId, EnvironmentId = _ctx.Command.EnvironmentId, SpecificMachineIds = PlacedMachineIds() }, ct).ConfigureAwait(false);

        if (preview.CanDeploy) return;

        var reasons = preview.BlockingReasons.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        throw new DeploymentValidationException($"The package cannot be deployed to environment {_ctx.Command.EnvironmentId}: {(reasons.Count == 0 ? "the deployment preview refused it" : string.Join("; ", reasons))}");
    }

    private async Task<int> CreateReleaseAsync(CancellationToken ct)
    {
        var command = new CreateReleaseCommand
        {
            SpaceId = _ctx.Package.SpaceId,
            ProjectId = _ctx.Applied.ProjectId,
            ChannelId = _ctx.Applied.ChannelId,
            Version = _ctx.Package.Version,
            SelectedPackages = _ctx.Applied.PackageActionNames.Select(SelectedPackage).ToList()
        };

        // Publishing works out only the steps it owns (all selected above); a step a person added is left as it always was, never refused.
        var created = await releases.CreateReleaseAsync(command, new ReleaseDraftOptions { OnlyActions = _ctx.Applied.PackageActionNames, AskedPackageSha256 = _ctx.Package.Sha256 }, ct).ConfigureAwait(false);

        return created.Release.Id;
    }

    private CreateReleaseSelectedPackageDto SelectedPackage(string actionName)
    {
        return new CreateReleaseSelectedPackageDto { ActionName = actionName, PackageReferenceName = _ctx.Package.PackageId, Version = _ctx.Package.Version, FeedId = _ctx.FeedId };
    }

    private async Task StartDeploymentAsync(CancellationToken ct)
    {
        var command = new CreateDeploymentCommand { SpaceId = _ctx.Package.SpaceId, ReleaseId = _ctx.ReleaseId, EnvironmentId = _ctx.Command.EnvironmentId, SpecificMachineIds = PlacedMachineIds().Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList() };

        var created = await deployments.CreateDeploymentAsync(command, ct).ConfigureAwait(false);

        _ctx.DeploymentId = created.Deployment.Id;
        _ctx.TaskId = created.TaskId;
    }

    private List<int> PlacedMachineIds() => _ctx.Placement?.MachineIds.ToList() ?? [];

    private PublishPackageResponseData BuildResponse()
    {
        return new PublishPackageResponseData
        {
            ProjectId = _ctx.Applied.ProjectId,
            ProjectCreated = _ctx.Applied.ProjectCreated,
            ProcessUpdated = _ctx.Applied.ProcessUpdated,
            RecipeKind = _ctx.Recipe.Kind,
            ReleaseId = _ctx.ReleaseId,
            DeploymentId = _ctx.DeploymentId,
            TaskId = _ctx.TaskId
        };
    }

    private static List<string> NormalizeRoles(IEnumerable<string> roles)
    {
        var cleaned = (roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (cleaned.Count == 0)
            throw new RecipeInputInvalidException("targetRoles", "name at least one target role, the machines that should run the app");

        if (cleaned.Any(r => r.Contains(',', StringComparison.Ordinal)))
            throw new RecipeInputInvalidException("targetRoles", "a role cannot contain a comma");

        return cleaned;
    }

    private sealed class PublishContext
    {
        // Request
        public PublishPackageCommand Command { get; set; }
        public PublishPlacement Placement { get; set; }
        public List<string> TargetRoles { get; set; }

        // Package
        public int FeedId { get; set; }
        public BuiltInPackage Package { get; set; }
        public PackageFacts Facts { get; set; }
        public Project Project { get; set; }

        // Recipe
        public IDeployRecipe Recipe { get; set; }
        public DeploymentPlan Plan { get; set; }
        public IReadOnlyList<AppPart> PartsBefore { get; set; }
        public List<AppPart> Parts { get; set; }
        public Dictionary<string, string> Inputs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool KeepsFiles { get; set; }
        public bool KeepsFolderHere { get; set; }

        // What was stored for this environment until now: null when nothing ever was, empty when the app stopped keeping a folder.
        public string FolderBefore { get; set; }

        // The servers with its files, when none of its targets has any.
        public List<string> FilesElsewhere { get; set; }

        public bool HasDatabase { get; set; }
        public bool HasDatabaseHere { get; set; }
        public string DatabaseBefore { get; set; }
        public string ConnectionBefore { get; set; }
        public string DatabaseElsewhere { get; set; }

        public Dictionary<string, string> InputValues { get; set; }
        public PublishPreviewPackageScriptsDto PackageScripts { get; set; }
        public OwnStepsReview OwnSteps { get; set; }
        public OwnStepsDecision StepsDecision { get; set; }
        public AppVariablePlan Variables { get; set; }
        public bool VariablesChanged { get; set; }
        public AppliedPlan Applied { get; set; }
        public PlanApplicationPreview Previewed { get; set; }

        // Release and deployment
        public int ReleaseId { get; set; }
        public int DeploymentId { get; set; }
        public int TaskId { get; set; }
        public Persistence.Entities.Deployments.Release ExistingRelease { get; set; }
        public List<AppPart> ReleaseParts { get; set; }
        public List<string> PartsLeftAloneOn { get; set; } = [];
        public ReleaseWithoutSettingsException ReleaseIsWithout { get; set; }
        public DeploymentPreviewResult ReleasePreview { get; set; }
        public string EnvironmentName { get; set; }
        public List<Persistence.Entities.Deployments.Machine> Targets { get; set; }
        public List<PublishPreviewStepDto> Steps { get; set; }
    }
}
