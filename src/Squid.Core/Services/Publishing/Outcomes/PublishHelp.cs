using Squid.Core.Services.Plans;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using static Squid.Message.Models.Publishing.PublishHelpActions;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>The one place that says what helps with each way a publish can end. A code without a row does not pass the tests, so nobody is left with a bare failure.</summary>
public static class PublishHelp
{
    private const string Publisher = PublishHelpWho.Publisher;
    private const string Server = PublishHelpWho.Server;
    private const string Administrator = PublishHelpWho.Administrator;

    private sealed record Row(string Who, params string[] Actions)
    {
        public string[] Fields { get; init; }
        public string Repair { get; init; }
    }

    private static readonly Dictionary<string, Row> Codes = new(StringComparer.Ordinal)
    {
        // Reported by a recipe's script
        [PublishFailureCodes.NoDocker] = new(Server, Retry),
        [PublishFailureCodes.DockerUnreachable] = new(Server, Retry),
        [PublishFailureCodes.AgentTooOld] = new(Server, Retry),
        [PublishFailureCodes.ServerTooSmall] = new(Server, Retry),
        [PublishFailureCodes.PortTaken] = new(Server, Retry),
        [PublishFailureCodes.BuildFailed] = new(Publisher, NewVersion, OpenLog),
        [PublishFailureCodes.LocalhostOnly] = new(Publisher, NewVersion),
        [PublishFailureCodes.BuildTooLong] = new(Publisher, NewVersion, Retry),
        [PublishFailureCodes.ExitedAtStart] = new(Publisher, ChangeField, NewVersion, OpenLog) { Fields = ["variables"] },
        [PublishFailureCodes.RestartLoop] = new(Publisher, ChangeField, NewVersion, OpenLog) { Fields = ["variables"] },
        [PublishFailureCodes.OutOfMemory] = new(Publisher, NewVersion, Retry),
        [PublishFailureCodes.PortMismatch] = new(Publisher, ChangeField) { Fields = ["containerPort"], Repair = AppSetupRepairs.ContainerPort },
        [PublishFailureCodes.ErrorStatus] = new(Publisher, ChangeField, NewVersion, OpenLog) { Fields = ["healthPath", "containerPort"] },
        [PublishFailureCodes.NoAnswer] = new(Publisher, ChangeField, NewVersion, OpenLog) { Fields = ["healthPath", "containerPort"] },
        [PublishFailureCodes.KeepFolderUnusable] = new(Publisher, ChangeField, NewVersion, OpenLog) { Fields = ["keepFolder"] },
        [PublishFailureCodes.KeptFilesUnclear] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.KeptFilesGone] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.KeptFilesElsewhere] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.KeptFilesTooLarge] = new(Publisher, ChangeField, OpenLog, Retry) { Fields = ["keepFolder"] },
        [PublishFailureCodes.DatabaseFilesGone] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.DatabaseElsewhere] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.DatabaseNotReady] = new(Server, OpenLog, Retry),
        [PublishFailureCodes.DatabasePasswordWrong] = new(Publisher, OpenDeploy, OpenLog, Retry),
        [PublishFailureCodes.Unknown] = new(Publisher, OpenLog, Retry),

        // How a run ended
        [AppSetupResultCodes.PackageScriptsNotRun] = new(Publisher, Answer, OpenDeploy) { Fields = ["withoutPackageScripts"] },
        [AppSetupResultCodes.StepsChangedByHand] = new(Publisher, Answer) { Fields = ["steps"] },
        [AppSetupResultCodes.PublicValuesNotConfirmed] = new(Publisher, Answer, NewVersion) { Fields = ["confirmedPublicNames"] },
        [AppSetupResultCodes.ReleaseWithoutSettings] = new(Publisher, NewVersion),
        [AppSetupResultCodes.SourceUnusable] = new(Publisher, ChangeField, Retry) { Fields = ["sourceAddress"] },
        [AppSetupResultCodes.UnexpectedError] = new(Administrator, Retry, AskAdmin),
        [AppSetupResultCodes.AccessLost] = new(Administrator, AskAdmin),
        // Not shown for an app that exists: the publish that overtook the run is newer, and only the newest has help. The app's page shows what is there now.
        [AppSetupResultCodes.Superseded] = new(Publisher, Retry),
        [AppSetupResultCodes.Expired] = new(Publisher, Retry),
        [AppSetupResultCodes.Interrupted] = new(Publisher, Retry),
        [AppSetupResultCodes.AppDeleted] = new(Publisher, NewApp),

        // What an app says of itself
        [AppProblemCodes.ServerUnreachable] = new(Server, Retry),
        [AppProblemCodes.Waiting] = new(Publisher, OpenDeploy),
        [AppProblemCodes.Cancelled] = new(Publisher, Retry),
        [AppProblemCodes.TimedOut] = new(Publisher, Retry)
    };

    // Of AppSetupResultCodes.Refused, which alone says nothing about what helps.
    private static readonly Dictionary<string, Row> Reasons = new(StringComparer.Ordinal)
    {
        [PlanIssueCodes.PackageNotFound] = new(Publisher, NewVersion),
        [PlanIssueCodes.NoRecipeFits] = new(Publisher, NewVersion),
        [PlanIssueCodes.InputInvalid] = new(Publisher, ChangeField),
        [PlanIssueCodes.ValidationFailed] = new(Publisher, ChangeField),
        [PlanIssueCodes.Conflict] = new(Publisher, Retry),
        [PlanIssueCodes.Rejected] = new(Publisher, Retry),
        [PlanIssueCodes.RecipeUnknown] = new(Administrator, AskAdmin),
        [PlanIssueCodes.BuiltInFeedNotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.NotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.EnvironmentNotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.EnvironmentNotAllowedByLifecycle] = new(Administrator, AskAdmin),
        [PlanIssueCodes.DeploymentBlocked] = new(Administrator, AskAdmin, Retry),
        [PlanIssueCodes.TargetRolesConflict] = new(Publisher, OpenDeploy),
        [PlanIssueCodes.RecipeTargetMismatch] = new(Publisher, ChangeField, AskAdmin) { Fields = ["machineId"] },
        [PublishRefusalReasons.NameTaken] = new(Publisher, ChangeField) { Fields = ["name"] },
        [PublishRefusalReasons.SpaceNotReady] = new(Administrator, AskAdmin),
        [PublishRefusalReasons.ServerNotUsable] = new(Server, Retry),
        [PublishRefusalReasons.ServerFixed] = new(Publisher, NewApp),
        [PublishRefusalReasons.AppExists] = new(Publisher, NewVersion),
        [PublishRefusalReasons.PackageShared] = new(Administrator, AskAdmin)
    };

    // A new app has no server yet, so any other will do. That of an app that exists is fixed.
    private static readonly Dictionary<string, Row> ReasonsOfNewApps = new(StringComparer.Ordinal)
    {
        [PublishRefusalReasons.ServerNotUsable] = new(Publisher, ChangeField, Retry) { Fields = ["machineId"] }
    };

    private static readonly Row WithoutReason = new(Publisher, Retry);

    // A setting that only the project's own pages have.
    private static readonly Row SetInDeploy = new(Publisher, OpenDeploy);

    public static PublishHelpDto For(string code) => Write(Codes.GetValueOrDefault(code ?? string.Empty) ?? WithoutReason);

    /// <summary>For a publish that was refused. <paramref name="reason"/> is null for one that ended before reasons were kept.</summary>
    /// <param name="field">The field of the request that was refused, by its name there; null when it was none.</param>
    public static PublishHelpDto ForRefusal(string reason, string field, bool isNewApp)
    {
        var row = isNewApp && ReasonsOfNewApps.TryGetValue(reason ?? string.Empty, out var ofNewApp) ? ofNewApp : Reasons.GetValueOrDefault(reason ?? string.Empty) ?? WithoutReason;

        if (reason is PlanIssueCodes.InputInvalid or PlanIssueCodes.ValidationFailed) row = PublishRefusal.IsField(field) ? row with { Fields = [field] } : SetInDeploy;

        return Write(row);
    }

    internal static bool Knows(string code) => Codes.ContainsKey(code);

    internal static bool KnowsReason(string reason) => Reasons.ContainsKey(reason);

    internal static IEnumerable<(string Code, PublishHelpDto Help)> All => Codes.Concat(Reasons).Concat(ReasonsOfNewApps).Select(r => (r.Key, Write(r.Value)));

    private static PublishHelpDto Write(Row row) => new() { Who = row.Who, Actions = [.. row.Actions], Fields = row.Fields?.ToList(), Repair = row.Repair };
}
