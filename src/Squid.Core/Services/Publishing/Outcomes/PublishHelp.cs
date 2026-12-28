using Squid.Core.Services.Plans;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using static Squid.Message.Models.Publishing.PublishHelpActions;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>The one place that says what helps with each way a publish can end. A code without a row does not pass the tests, so nobody is left with a bare failure.</summary>
public static class PublishHelp
{
    private const string Person = PublishHelpWho.Person;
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
        [PublishFailureCodes.BuildFailed] = new(Person, NewVersion, OpenLog),
        [PublishFailureCodes.LocalhostOnly] = new(Person, NewVersion),
        [PublishFailureCodes.BuildTooLong] = new(Person, NewVersion, Retry),
        [PublishFailureCodes.ExitedAtStart] = new(Person, ChangeField, NewVersion, OpenLog) { Fields = ["variables"] },
        [PublishFailureCodes.RestartLoop] = new(Person, ChangeField, NewVersion, OpenLog) { Fields = ["variables"] },
        [PublishFailureCodes.OutOfMemory] = new(Person, NewVersion, Retry),
        [PublishFailureCodes.PortMismatch] = new(Person, ChangeField) { Fields = ["containerPort"], Repair = AppSetupRepairs.ContainerPort },
        [PublishFailureCodes.ErrorStatus] = new(Person, ChangeField, NewVersion, OpenLog) { Fields = ["healthPath", "containerPort"] },
        [PublishFailureCodes.NoAnswer] = new(Person, ChangeField, NewVersion, OpenLog) { Fields = ["healthPath", "containerPort"] },
        [PublishFailureCodes.Unknown] = new(Person, OpenLog, Retry),

        // How a run ended
        [AppSetupResultCodes.PackageScriptsNotRun] = new(Person, Answer, OpenDeploy) { Fields = ["withoutPackageScripts"] },
        [AppSetupResultCodes.StepsChangedByHand] = new(Person, Answer) { Fields = ["steps"] },
        [AppSetupResultCodes.PublicValuesNotConfirmed] = new(Person, Answer, NewVersion) { Fields = ["confirmedPublicNames"] },
        [AppSetupResultCodes.ReleaseWithoutSettings] = new(Person, NewVersion),
        [AppSetupResultCodes.SourceUnusable] = new(Person, ChangeField) { Fields = ["sourceAddress"] },
        [AppSetupResultCodes.UnexpectedError] = new(Administrator, Retry, AskAdmin),
        [AppSetupResultCodes.AccessLost] = new(Administrator, AskAdmin),
        [AppSetupResultCodes.Superseded] = new(Person, Retry),
        [AppSetupResultCodes.Expired] = new(Person, Retry),
        [AppSetupResultCodes.Interrupted] = new(Person, Retry),
        [AppSetupResultCodes.AppDeleted] = new(Person, NewApp),

        // What an app says of itself
        [AppProblemCodes.ServerUnreachable] = new(Server, Retry),
        [AppProblemCodes.Waiting] = new(Person, OpenDeploy),
        [AppProblemCodes.Cancelled] = new(Person, Retry),
        [AppProblemCodes.TimedOut] = new(Person, Retry)
    };

    // Of AppSetupResultCodes.Refused, which alone says nothing about what helps.
    private static readonly Dictionary<string, Row> Reasons = new(StringComparer.Ordinal)
    {
        [PlanIssueCodes.PackageNotFound] = new(Person, NewVersion),
        [PlanIssueCodes.NoRecipeFits] = new(Person, NewVersion),
        [PlanIssueCodes.InputInvalid] = new(Person, ChangeField),
        [PlanIssueCodes.ValidationFailed] = new(Person, ChangeField),
        [PlanIssueCodes.Conflict] = new(Person, Retry),
        [PlanIssueCodes.Rejected] = new(Person, Retry),
        [PlanIssueCodes.RecipeUnknown] = new(Administrator, AskAdmin),
        [PlanIssueCodes.BuiltInFeedNotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.NotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.EnvironmentNotFound] = new(Administrator, AskAdmin),
        [PlanIssueCodes.EnvironmentNotAllowedByLifecycle] = new(Administrator, AskAdmin),
        [PlanIssueCodes.DeploymentBlocked] = new(Administrator, AskAdmin, Retry),
        [PlanIssueCodes.TargetRolesConflict] = new(Person, OpenDeploy),
        [PlanIssueCodes.RecipeTargetMismatch] = new(Person, ChangeField, AskAdmin) { Fields = ["machineId"] },
        [PublishRefusalReasons.NameTaken] = new(Person, ChangeField) { Fields = ["name"] },
        [PublishRefusalReasons.SpaceNotReady] = new(Administrator, AskAdmin),
        [PublishRefusalReasons.ServerNotUsable] = new(Server, Retry),
        [PublishRefusalReasons.ServerFixed] = new(Person, NewApp),
        [PublishRefusalReasons.AppExists] = new(Person, NewVersion),
        [PublishRefusalReasons.PackageShared] = new(Administrator, AskAdmin)
    };

    private static readonly Row WithoutReason = new(Person, Retry);

    // A setting that only the project's own pages have.
    private static readonly Row SetInDeploy = new(Person, OpenDeploy);

    public static PublishHelpDto For(string code) => Write(Codes.GetValueOrDefault(code ?? string.Empty) ?? WithoutReason);

    /// <summary>For a publish that was refused. <paramref name="reason"/> is null for one that ended before reasons were kept.</summary>
    /// <param name="field">The field of the request that was refused, by its name there; null when it was none.</param>
    public static PublishHelpDto ForRefusal(string reason, string field)
    {
        var row = Reasons.GetValueOrDefault(reason ?? string.Empty) ?? WithoutReason;

        if (reason is PlanIssueCodes.InputInvalid or PlanIssueCodes.ValidationFailed) row = PublishRefusal.IsField(field) ? row with { Fields = [field] } : SetInDeploy;

        return Write(row);
    }

    internal static bool Knows(string code) => Codes.ContainsKey(code);

    internal static bool KnowsReason(string reason) => Reasons.ContainsKey(reason);

    internal static IEnumerable<(string Code, PublishHelpDto Help)> All => Codes.Concat(Reasons).Select(r => (r.Key, Write(r.Value)));

    private static PublishHelpDto Write(Row row) => new() { Who = row.Who, Actions = [.. row.Actions], Fields = row.Fields?.ToList(), Repair = row.Repair };
}
