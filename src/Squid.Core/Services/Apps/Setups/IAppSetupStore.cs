using System.Globalization;
using Npgsql;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Settings.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>How many runs may be open at once.</summary>
public sealed record AppSetupLimits(int PerPerson, int PerSpace, int FetchingPerPerson, int FetchingPerSpace, int Fetching)
{
    public static AppSetupLimits Of(AppSetupSetting setting) => new(setting.MaxOpenPerPerson, setting.MaxOpenPerSpace, setting.MaxFetchingPerPerson, setting.MaxFetchingPerSpace, setting.MaxFetching);
}

/// <summary>What a run from a repository publishes, once it is stored: the version, its file, and what the source turned out to be.</summary>
public sealed record AppSetupFetched(string Version, string PackageSha256, string Source, AppSourcePlace Place);

/// <summary>What is stored with a new run and is not part of it.</summary>
/// <param name="ProtectedVariables">What <see cref="IAppSetupVariables.Protect"/> made; null for a run that gives none.</param>
/// <param name="ProtectedAccessToken">What <see cref="IAppSourceTokens.Protect"/> made; null for a run that gives none.</param>
/// <param name="ConfirmedPublicValues">What the person who starts it confirmed with it. There only when the run is.</param>
public sealed record AppSetupExtras(string ProtectedVariables, string ProtectedAccessToken, IReadOnlyList<PublicValueConfirmation> ConfirmedPublicValues);

/// <summary>What a publish made, and from where; null <paramref name="Place"/> for a package that was uploaded.</summary>
public sealed record AppSetupDeployment(int ProjectId, int DeploymentId, int TaskId, AppSourcePlace Place = null);

/// <summary>Why a publish failed, and the one setting that is changed for the next: the port the app listens on in its container.</summary>
public sealed record AppSetupRepair(string Code, string Detail, int FromPort, int ContainerPort)
{
    public string Changed => AppSetupRepairs.ContainerPort;

    public string From => FromPort.ToString(CultureInfo.InvariantCulture);

    public string To => ContainerPort.ToString(CultureInfo.InvariantCulture);
}

/// <summary>How a run ended.</summary>
public sealed record AppSetupOutcome(AppSetupStatus Status, string Code = null, string Detail = null)
{
    /// <summary>Why publishing refused it; null when it ended otherwise.</summary>
    public PublishRefusal Refusal { get; init; }

    public static AppSetupOutcome Failed(string code, string detail = null) => new(AppSetupStatus.Failed, code, detail);

    public static AppSetupOutcome Refused(Exception exception, string answer) => Failed(AppSetupResultCodes.Refused, answer) with { Refusal = PublishRefusal.Of(exception) };
}

/// <summary>
/// Every write of a run that publishes an app. A run is worked on by whoever holds its claim: a number that goes up each time a server takes it. Every write of a holder names it and does nothing once another server took the run,
/// so a server that was only slow cannot change what its successor did.
/// </summary>
public interface IAppSetupStore : ISingletonDependency
{
    /// <summary>
    /// Adds a queued run, with the newest project and deployment there are now, and the version's file unless the run names one, and answers its id; null when a run of the same package is open. Throws <see cref="Exceptions.AppSetupLimitReachedException"/> and, for one that has a source, <see cref="Exceptions.AppSetupFetchLimitReachedException"/>. Counted under a
    /// lock per space, so runs started together cannot pass the limits.
    /// </summary>
    Task<int?> AddAsync(AppSetupRun run, AppSetupExtras extras, AppSetupLimits limits, CancellationToken ct);

    /// <summary>What was added with the run, for its holder alone: it is no property of <see cref="AppSetupRun"/>, so that nothing else loads it. Emptied when the run waits for its deployment or is over.</summary>
    /// <returns>Null when there is nothing; false for a claim that no longer holds the run.</returns>
    Task<(bool IsHeld, string Value)> ReadVariablesAsync(int runId, int claim, CancellationToken ct);

    /// <summary>Takes a run that is queued, or whose holder stopped renewing; answers the claim, or null when there is nothing to do or somebody else has it.</summary>
    Task<int?> ClaimAsync(int runId, string owner, TimeSpan lease, int maxFailures, CancellationToken ct);

    /// <returns>Whether the claim still holds the run.</returns>
    Task<bool> RenewAsync(int runId, int claim, TimeSpan lease, CancellationToken ct);

    /// <summary>Gives the run back. <paramref name="failed"/> counts against it; a server that is only shutting down has not failed it.</summary>
    Task ReleaseAsync(int runId, int claim, bool failed);

    /// <summary>What the run publishes is stored: its version, and what its source turned out to be. From here on it goes on like a run of an uploaded package. The repository and its access token are kept for the app.</summary>
    /// <returns>Null when the claim no longer holds the run or it was cancelled.</returns>
    Task<AppSourceTokenChange?> KeepFetchedAsync(int runId, int claim, AppSetupFetched fetched, CancellationToken ct);

    /// <summary>In the caller's transaction, which stores the copy: the run publishes this copy of its version from here on. Once per run.</summary>
    /// <returns>False when the claim no longer holds the run, or it has made its copy.</returns>
    Task<bool> UseCopyAsync(NpgsqlTransaction transaction, int runId, int claim, string version, CancellationToken ct);

    /// <summary>
    /// Right before publishing: from here on the run can no longer simply be cancelled, and it has used one of its publishes. The same publish when it is begun again after an interruption. This is the one place that asks
    /// whether what was approved still covers a second or later one.
    /// </summary>
    /// <returns>False when the claim no longer holds the run, it was cancelled, or the approval does not cover this publish: nothing may be published.</returns>
    Task<bool> BeginPublishAsync(int runId, int claim, CancellationToken ct);

    /// <summary>The run waits for its deployment and nobody holds it. When the deployment is over already, the run is queued again at once. The repository it was published from is the app's from now on.</summary>
    Task<AppSourceTokenChange> WaitForDeploymentAsync(int runId, int claim, AppSetupDeployment deployment, CancellationToken ct);

    /// <summary>The last publish failed for a reason Squid can repair: its attempt ends, and the run is queued for the next one with the changed setting.</summary>
    /// <returns>False when the claim no longer holds the run, or the approval does not cover another publish; then nothing is changed.</returns>
    Task<bool> RepairAsync(int runId, int claim, AppSetupRepair repair, CancellationToken ct);

    Task FinishAsync(int runId, int claim, AppSetupOutcome outcome, CancellationToken ct);

    /// <returns>True when the run had published nothing and is over now.</returns>
    Task<bool> TryCancelAsync(int runId, CancellationToken ct);

    /// <summary>Queues the runs that wait for this task, if it is over; answers their ids.</summary>
    Task<List<int>> WakeByTaskAsync(int taskId, CancellationToken ct);

    /// <summary>Queues every run whose deployment is over, or gone.</summary>
    Task<List<int>> WakeAllAsync(CancellationToken ct);

    /// <summary>Ends the runs that were left behind too often.</summary>
    Task EndInterruptedAsync(int maxFailures, CancellationToken ct);

    /// <summary>The runs a server could take now, oldest first.</summary>
    Task<List<int>> FindDueAsync(int limit, CancellationToken ct);

    /// <summary>The spaces that have runs which are over; one that was deleted is among them.</summary>
    Task<List<int>> FindSpacesWithFinishedAsync(CancellationToken ct);

    /// <summary>Deletes one batch of a space's runs that ended before <paramref name="keep"/> ago, with their attempts; answers how many. Zero also while another server does it.</summary>
    Task<int> DeleteFinishedAsync(int spaceId, TimeSpan keep, int batch, CancellationToken ct);

    /// <summary>As the other, but of all runs that are over, except the last <paramref name="keep"/> of each app.</summary>
    Task<int> DeleteAllButLastAsync(int spaceId, int keep, int batch, CancellationToken ct);
}
