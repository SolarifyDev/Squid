using System.Text.Json;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Plans.Previewers.Publishing;

/// <summary>
/// A publish's preview: the publish service runs every check publishing makes before it writes (the package is stored and inspected, the recipe exists and fits,
/// the inputs are valid, the project name is free or the package's project is the caller's to change, its group and lifecycle exist, the lifecycle lets the
/// release go to the environment, the environment has targets for the roles) and describes what it would do. A refusal is a blocker under a stable code; the
/// description is the rich content and, one line each, the details a person confirms (every value written through <see cref="PersonText"/>). What it found
/// is stamped, so a plan of it drifts when any of it changes. Its environment is a declared target, so it adds no other.
/// </summary>
public sealed class PublishPackagePreviewer(IPublishService publishing) : OperationPreviewer<PublishPackageCommand>, IOperationStateStamper
{
    public const string TargetRolesField = "targetRoles";

    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    // The preview this scope last made, so stamping the command just previewed does not run the checks again.
    private (object Command, PublishPreviewDto Preview) _last;

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(PublishPackageCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        try
        {
            var publish = await PreviewOnceAsync(command, ct).ConfigureAwait(false);

            preview.Rich = JsonSerializer.SerializeToElement(publish, RichOptions);
            preview.Details.AddRange(DetailsOf(publish));
        }
        catch (Exception ex) when (IsRefusal(ex))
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
            return (await PreviewOnceAsync((PublishPackageCommand)message, ct).ConfigureAwait(false)).StateStamp;
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            return $"refused:{BlockerOf(ex).Code}:{ex.Message}";
        }
    }

    private async Task<PublishPreviewDto> PreviewOnceAsync(PublishPackageCommand command, CancellationToken ct)
    {
        if (ReferenceEquals(_last.Command, command)) return _last.Preview;

        var publish = await publishing.PreviewAsync(command, ct).ConfigureAwait(false);

        _last = (command, publish);

        return publish;
    }

    /// <summary>The refusals publishing makes before it writes: anything else is a failure of the preview itself.</summary>
    public static bool IsRefusal(Exception exception) => exception is BuiltInPackageNotFoundException or PublishPackageReplacedException or PublicValuesNotConfirmedException or PackageScriptsNotRunException or StepsChangedByHandException or BuiltInPackageNoLongerStoredException or BuiltInFeedNotFoundException or PublishFactsMissingException or PublishRecipeUnknownException or PublishNoRecipeFitsException or RecipeInputInvalidException or PublishDefaultsMissingException or PublishProjectNameConflictException or PublishTargetRolesConflictException or PublishRecipeTargetMismatchException or DeploymentValidationException or IResourceNotFoundException or PermissionDeniedException or CrossSpaceAccessDeniedException;

    public static PlanIssueDto BlockerOf(Exception exception) => exception switch
    {
        BuiltInPackageNotFoundException or BuiltInPackageNoLongerStoredException => Issue(PlanIssueCodes.PackageNotFound, exception),
        BuiltInFeedNotFoundException => Issue(PlanIssueCodes.BuiltInFeedNotFound, exception),
        PublishRecipeUnknownException => Issue(PlanIssueCodes.RecipeUnknown, exception),
        PublishNoRecipeFitsException or PublishFactsMissingException => Issue(PlanIssueCodes.NoRecipeFits, exception),
        ReleaseWithoutSettingsException without => Issue(PlanIssueCodes.ReleaseWithoutSettings, exception, without.Input),
        RecipeInputInvalidException invalid => Issue(PlanIssueCodes.InputInvalid, exception, FieldOf(invalid.Input)),
        PublicValuesNotConfirmedException => Issue(PlanIssueCodes.PublicValuesNotConfirmed, exception, PublicValuesNotConfirmedException.Field),
        PublishPackageReplacedException => Issue(PlanIssueCodes.Conflict, exception, "packageSha256"),
        PackageScriptsNotRunException => Issue(PlanIssueCodes.PackageScriptsNotRun, exception, PackageScriptsNotRunException.Field),
        StepsChangedByHandException steps => StepsIssue(steps),
        PublishTargetRolesConflictException => Issue(PlanIssueCodes.TargetRolesConflict, exception, TargetRolesField),
        PublishRecipeTargetMismatchException => Issue(PlanIssueCodes.RecipeTargetMismatch, exception, nameof(PublishPackageCommand.RecipeKind)),
        DeploymentEntityNotFoundException { EntityType: "Environment" } => Issue(PlanIssueCodes.EnvironmentNotFound, exception, nameof(PublishPackageCommand.EnvironmentId)),
        PublishEnvironmentNotAllowedException => Issue(PlanIssueCodes.EnvironmentNotAllowedByLifecycle, exception, nameof(PublishPackageCommand.EnvironmentId)),
        DeploymentValidationException => Issue(PlanIssueCodes.DeploymentBlocked, exception),
        _ => PlanIssues.Single(exception)
    };

    // The roles, the variables and the parts are fields of the request; every other input is a key of its inputs.
    private static string FieldOf(string input) => input is TargetRolesField or AppVariableService.Field or AppPartRules.Field ? input : $"inputs.{input}";

    /// <summary>What the publish will do, one line each, as a person reads it before confirming; every value is cleaned and cut.</summary>
    public static IEnumerable<string> DetailsOf(PublishPreviewDto publish)
    {
        yield return $"Package {V(publish.PackageId)} {V(publish.Version)}, recipe {V(publish.RecipeKind)}";

        if (publish.Build?.LeavesOwnDockerfile == true) yield return "The package's own Dockerfile is not used: Squid builds this app with the one it writes. To use the package's own, write \"recipe: dockerfile\" in squid.yaml";

        yield return publish.Project.IsNew ? $"Create project \"{V(publish.Project.Name)}\"" : $"Use project \"{V(publish.Project.Name)}\" (#{publish.Project.Id})";
        yield return ProcessLine(publish);

        foreach (var file in publish.PackageScripts?.Files ?? []) yield return $"{V(file)} is in the package. Squid {(publish.PackageScripts.RanBefore ? "no longer runs" : "does not run")} it on the target";

        if (publish.ChangedSteps is { } changed) yield return changed.Answer == PublishStepsAnswers.Keep ? "The steps Squid made for this app were changed by hand and stay as they are, for the later versions too" : $"The steps {Join(changed.Names)} were changed by hand. Squid makes them again and what was changed is lost";

        for (var index = 0; index < publish.Steps.Count; index++) yield return StepLine(index + 1, publish.Steps[index]);

        foreach (var (name, value) in publish.Inputs) yield return $"Set {V(name)} = {V(value)} for {V(publish.Deployment.EnvironmentName)}";

        foreach (var line in KeptFilesLines(publish.KeptFiles)) yield return line;

        foreach (var line in DatabaseLines(publish.Database)) yield return line;

        foreach (var variable in publish.Variables) yield return $"{VariableAction(variable.Change)} {V(variable.Name)}{(variable.Part == null ? string.Empty : $" of the part {V(variable.Part)}")}{(variable.IsSensitive ? " (a secret)" : string.Empty)} for {V(publish.Deployment.EnvironmentName)}{(variable.AlsoOnVariablesPage ? ". The project's Variables page also has one by this name, which stays as it is. If that one is for certain targets, roles, steps or several environments, the app may get it instead" : string.Empty)}";

        foreach (var part in publish.Parts ?? []) yield return PartLine(part);

        foreach (var variable in publish.StoredPartVariables ?? []) yield return StoredVariableLine(variable);

        foreach (var line in ReleaseLines(publish.Release)) yield return line;

        yield return $"Deploy to {V(publish.Deployment.EnvironmentName)} (#{publish.Deployment.EnvironmentId}) on {Join(publish.Deployment.Targets)} (roles {Join(publish.Deployment.TargetRoles)})";
    }

    // A person who reads that files are kept expects a backup, and that going back brings them back. Neither is so.
    private static IEnumerable<string> KeptFilesLines(PublishPreviewKeptFilesDto files)
    {
        if (files?.Folder != null)
        {
            yield return $"The new version gets a copy of the files in {V(files.Folder)}, made while the app is offline. With more than {files.LimitMegabytes} MB there, nothing is changed and the publish fails";
            yield return "If the new version fails right after it came online, the version before starts again with its own files, and what was written in between is lost. Going back to an earlier version later does not bring earlier files back. This is no backup";
        }

        if (files?.OnlyOnServers is { } servers) yield return $"Those files are on {Join(servers)} and on none of the targets, so the deployment will stop there and change nothing. Publish to that server, or have a person say on the app's page that the files are not needed";

        if (files?.Written is { } written) yield return $"The app seems to write files while it runs ({V(written.File)}{(written.Folders.Count == 0 ? string.Empty : $": {Join(written.Folders)}")}). They are lost with every new version, unless inputs.keepFolder names their folder in the container";

        if (files?.FolderBefore != null && files.FolderBefore != files.Folder) yield return $"The files kept in {V(files.FolderBefore)} until now stay on the server, but the app no longer has them";
    }

    private static IEnumerable<string> DatabaseLines(PublishPreviewDatabaseDto database)
    {
        if (database?.Kind != null)
        {
            yield return $"{(database.KindBefore == null ? "Make" : "Keep")} a {V(database.Kind)} database for the app on the same server, which only the app reaches. The app finds it with {Join(database.Variables)}";

            if (database.KindBefore == null) yield return "Its data stays there over new versions. Going back to an earlier version does not bring earlier data back. This is no backup";
        }

        if (database?.Migrations is { } migrations) yield return $"The project changes its tables with {V(migrations)}. If the app does so when it starts, that happens before the new version replaces the running one, and going back to an earlier version does not undo it";

        if (database?.OnlyOnServer is { } server) yield return $"The data of the app is on {V(server)} and on none of the targets, so the deployment will stop there and change nothing. Publish to that server";

        if (database?.Needed is { } needed) yield return $"The app seems to need a {V(needed.Kind)} database ({V(needed.File)}), and nothing gives it one. inputs.database = {V(needed.Kind)} has Squid make one on the same server, or give the address of one in the variable {V(needed.Variable)}";

        if (database is { Kind: null, KindBefore: not null }) yield return $"The app no longer gets its {V(database.KindBefore)} database. The data stays on the server";
    }

    // Whoever approves the plan reads what is built, started and opened, and for a changed part what it was. A value is never cut short: its end would be approved unseen.
    private static string PartLine(PublishPreviewPartDto part) => part.Change switch
    {
        AppPartChange.Add => $"Add the part {V(part.Name)}{SettingsText(part.Now)}",
        AppPartChange.Change => $"Change the part {V(part.Name)}: {string.Join("; ", ChangedSettings(part))}",
        AppPartChange.Remove => $"Take away the part {V(part.Name)}",
        _ => $"Keep the part {V(part.Name)}{SettingsText(part.Now)}"
    };

    private static string SettingsText(AppPart part)
    {
        var set = PartsOfApp.SettingsOf(part).Where(s => s.Value != null).Select(s => $"{s.Name}={PersonText.LongValue(s.Value)}").ToList();

        return set.Count == 0 ? string.Empty : $", {string.Join(", ", set)}";
    }

    private static IEnumerable<string> ChangedSettings(PublishPreviewPartDto part)
    {
        return PartsOfApp.SettingsOf(part.Before).Zip(PartsOfApp.SettingsOf(part.Now)).Where(s => s.First.Value != s.Second.Value).Select(s => $"{s.First.Name} from {Text(s.First.Value)} to {Text(s.Second.Value)}");

        static string Text(string value) => value == null ? "not set" : $"\"{PersonText.LongValue(value)}\"";
    }

    private static string StoredVariableLine(PublishPreviewStoredVariableDto variable)
    {
        if (variable.Name == null) return $"The part {V(variable.Part)} gets variables that were stored for an earlier part of this name. You may not see which";

        var name = $"{V(variable.Name)}{(variable.IsSensitive ? " (a secret)" : string.Empty)}";

        return variable.Used ? $"The part {V(variable.Part)} gets {name}, which was stored for an earlier part of this name" : $"{name} is still stored for the part {V(variable.Part)}, which the app no longer has: nothing uses it";
    }

    private static string VariableAction(AppVariableChange change) => change switch
    {
        AppVariableChange.Set => "Set the app's variable",
        AppVariableChange.Generate => "Make a random value for the app's variable",
        AppVariableChange.Remove => "Remove the app's variable",
        _ => "Keep the app's variable"
    };

    private static string ProcessLine(PublishPreviewDto publish) => publish.Process switch
    {
        PublishProcessChange.Create => $"Create a process of {publish.Steps.Count} steps:",
        PublishProcessChange.Rebuild => $"Rebuild the steps publishing owns; the process will have {publish.Steps.Count} steps (a person's steps stay where they are):",
        _ => $"Keep the process as it is, {publish.Steps.Count} steps:"
    };

    private static string StepLine(int number, PublishPreviewStepDto step)
    {
        var package = step.PackageId == null ? string.Empty : $", package {V(step.PackageId)}";
        var properties = string.Join(", ", step.Properties.Select(p => $"{V(p.Key)}={V(p.Value)}"));

        return $"Step {number} \"{V(step.Name)}\" ({SourceOf(step.Source)}): {V(step.ActionTypeName)}{package}{(properties.Length == 0 ? string.Empty : $", {properties}")}";
    }

    private static string SourceOf(PublishStepSource source) => source switch
    {
        PublishStepSource.Recipe => "new",
        PublishStepSource.Publishing => "kept",
        _ => "a person's, kept"
    };

    private static IEnumerable<string> ReleaseLines(PublishPreviewReleaseDto release)
    {
        if (release.IsNew)
        {
            yield return $"Create release {V(release.Version)} with the process above";
            yield break;
        }

        yield return $"Use release {V(release.Version)} (#{release.Id}): it deploys the process it was saved with: {Join(release.Steps)}";

        if (release.RefreshesVariables) yield return $"Refresh release {V(release.Version)}'s variable snapshot";
    }

    private static string Join(IEnumerable<string> values) => string.Join(", ", values.Select(V));

    private static string V(string value) => PersonText.Value(value);

    // An agent that may publish need not be allowed to read the process, so it gets here what the answer has to name.
    private static PlanIssueDto StepsIssue(StepsChangedByHandException exception) => new() { Code = PlanIssueCodes.StepsChangedByHand, Field = StepsChangedByHandException.Field, Message = $"{exception.Message} ({StepsChangedByHandException.Sha256Field}: {exception.Steps.Sha256})" };

    private static PlanIssueDto Issue(string code, Exception exception, string field = null) => new() { Code = code, Field = field, Message = exception.Message };
}
