using System.Net;
using Squid.Api.Errors;
using Squid.Api.LiveEvents.Exceptions;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Constants;
using Squid.Message.Enums.Machines;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Machines;
using Squid.Message.Requests.OctopusImport;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// The one line an AI agent reads after a failed tool call to decide what to do next, from the error envelope (<see cref="SquidErrorResponses"/>):
/// its error kind first, then its status code. Every failure has one.
/// </summary>
public static class McpNextSteps
{
    public const string TellTheUser = "A person must do this in Squid; tell the user, and do not retry.";

    public const string PreviewFirst = "This operation changes state: preview it with squid_preview_plan (or a squid_plan_* tool), then apply the plan with squid_apply_plan.";

    public const string PreviewAgain = "Preview the same operations again (squid_preview_plan, or the squid_plan_* tool you used), then apply the new plan with squid_apply_plan.";

    /// <summary>For the in-product assistant, whose plan waits for a person's approval: its own <c>confirmedPlanId</c> counts for nothing, so all it can do is wait.</summary>
    public const string AwaitPersonsApproval = "Nothing changed. The person was asked to approve this plan in Squid and has not yet: tell them it waits for their approval, and do not apply it again or try to confirm it yourself.";

    /// <summary>For a plan with a decision only a person can take: what the agent or its client says a person confirmed does not count.</summary>
    public const string ApproveInSquid = "Nothing changed. Show this summary to the user and tell them that only they can decide it, in Squid itself: the plan waits there for their approval. Once they say they approved it, call squid_apply_plan again with the same arguments. A confirmedPlanId does not count here.";

    /// <summary>
    /// A retry of an apply under the key derived from its token that no longer matches what was stored: the plan was already applied with the
    /// confirmation it got then (when Squid asked the person, the model cannot send that answer again). Its result stands.
    /// </summary>
    public const string AlreadyApplied = "This plan was already applied, with the confirmation it got then (which this call does not repeat). Do not apply it again: follow a deployment with squid_wait_task (its taskId was in the first result) or read what it created with the list tools.";

    public static string For(SquidResponse envelope, Exception exception) => ForErrorKind(envelope, exception) ?? ForStatus(envelope);

    /// <summary>What to do after an apply: follow what it started, or, when an operation failed or the call was interrupted, resume it with a new key.</summary>
    public static string ForApplied(ApplyPlanResultDto applied) => applied.Status switch
    {
        PlanApplyStatus.Applied when applied.Operations.Select(o => o.Data).OfType<TargetEnrollmentTicketDto>().FirstOrDefault() is { } ticket => ForEnrollmentTicket(ticket),
        PlanApplyStatus.Applied when applied.Operations.Select(o => o.Data).OfType<UpgradeMachineResponseData>().Where(u => u.Status == MachineUpgradeStatus.Initiated).ToList() is { Count: > 0 } upgrades => ForStartedUpgrades(upgrades),
        PlanApplyStatus.Applied when applied.Operations.Select(o => o.Data).OfType<ConfirmOctopusImportResponseData>().Select(c => c.Session).FirstOrDefault(IsImported) is { } session => $"The import runs in the background. Follow it with {McpTools.WaitImport}: {ImportArguments(session.SessionId, session.LastConfirmationFailure?.AttemptId)}. Tell the user how far it is.",
        PlanApplyStatus.Applied => "Applied. Follow a deployment it started with squid_wait_task (taskId in that operation's data), and tell the user what it is doing.",
        PlanApplyStatus.Interrupted => "The apply was interrupted; what ran stays applied. To resume, call squid_apply_plan again with the same arguments and a new idempotencyKey.",
        _ => "An operation failed (see its errors) and the ones after it did not run; what ran before it stays applied. Calling again with the same arguments answers this same result: fix the cause, then call squid_apply_plan with the same arguments and a new idempotencyKey to resume, or preview the plan again."
    };

    /// <summary>What to do after an answer that runs on: a task or a wait on one (follow it until it finishes, then report how it ended), or an upload ticket (upload the file). Null for other data.</summary>
    public static string ForRead(object data) => data switch
    {
        ServerTaskProgressUpdateDto update => ForProgress(update),
        ServerTaskSummaryDto task => ForTask(task),
        MachineUpgradeProgressDto upgrade => ForUpgrade(upgrade),
        OctopusImportRunDto import => ForImport(import),
        PagedResult<InterruptionDto> interruptions => ForInterruptions(interruptions),
        PackageUploadTicketDto ticket => ForUploadTicket(ticket),
        PackageUploadTicketStatusDto upload => ForUpload(upload),
        RecipeRecommendationsDto recommendations => ForRecommendations(recommendations),
        _ => null
    };

    /// <summary>
    /// Install the target: from the agent's shell when it can reach the host or cluster, otherwise by the person. The commands carry a one-time
    /// ticket (as secret as a password). Then confirm the target with the list tool. A stored replay of the apply holds no commands: plan a new ticket.
    /// </summary>
    public static string ForEnrollmentTicket(TargetEnrollmentTicketDto ticket) => ticket.InstallCommands is { Count: > 0 } ? $"Run the recommended install command for the target's system (or the one the user picks) before {ticket.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC: from your shell if you can reach that host or cluster, otherwise give it to the user to run there. It carries a one-time ticket: treat it as a password, never write it to files or chat logs beyond handing it over. Then call {McpTools.ListTargets} until the target is listed and healthy." : $"This answer holds no install commands (a stored replay never keeps them): plan a new ticket with {McpTools.PlanEnrollTarget}.";

    /// <summary>
    /// Publish with the best recipe that can render a plan and runs in the environment, giving each of its inputs as the input describes it (an image is built and
    /// pushed by the agent or the person first); or why none can: never inspected, squid.yaml names no real recipe, none renders, or none runs on the environment's targets.
    /// </summary>
    public static string ForRecommendations(RecipeRecommendationsDto recommendations)
    {
        var selection = recommendations.Selection;
        var usable = selection.Candidates.Where(c => c.Problem == null).ToList();
        var best = usable.FirstOrDefault(c => c.RunsInEnvironment != false);

        if (!recommendations.Inspected) return $"This version was pushed before packages were inspected: upload it again ({McpTools.PreparePackageUpload}), or build the steps yourself (squid_list_step_types).";

        if (selection.UnknownRecipe != null) return $"squid.yaml names the recipe '{selection.UnknownRecipe}', which does not exist: pass recipeKind (one of validKinds) to {McpTools.PlanPublish}, or fix squid.yaml and upload again.";

        if (usable.Count == 0) return "No recipe can render a plan for this version (each candidate's problem says why): fix the package and upload it again, or build the steps yourself (squid_list_step_types).";

        if (best == null) return $"No recipe runs in this environment: {usable[0].EnvironmentMismatch} Add a target of a kind a recipe runs on, or publish to another environment; do not change targets unasked.{PinNote(selection)}";

        var inputs = best.Inputs.Count == 0 ? string.Empty : $" and inputs {string.Join("; ", best.Inputs.Select(i => $"{i.Name}: {i.Description}"))}";
        var unverified = recommendations.EnvironmentId == null ? " Pass environmentId to check the recipes against the targets of the environment you publish to." : string.Empty;

        return $"Publish with {McpTools.PlanPublish}, recipeKind \"{best.Kind}\"{inputs}.{unverified}{PinNote(selection)}";
    }

    // A recipe squid.yaml names is listed first whatever its score or fit, so the agent is told why the order is not the ranking.
    private static string PinNote(RecipeSelection selection) => string.IsNullOrWhiteSpace(selection.RequestedKind) ? string.Empty : $" squid.yaml pins the recipe '{selection.RequestedKind.Trim()}', so it is listed first whatever its score or where it runs; pass recipeKind to use another.";

    /// <summary>
    /// Upload the file: from the agent's shell with the curl, or, without a shell, by the person on the upload page. Then recommend recipes. A
    /// page-mode ticket that names no file has no curl: the person uploads, and the agent waits for it.
    /// </summary>
    public static string ForUploadTicket(PackageUploadTicketDto ticket) => ticket.Curl == null ? ForPageUpload(ticket) : $"If you can run a shell, run the curl with <file> replaced by the file's path, before {ticket.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC; otherwise ask the user to {WhereToUpload(ticket)} and choose the file. Then call {McpTools.RecommendRecipes} with the package id and version.";

    private static string ForPageUpload(PackageUploadTicketDto ticket) => $"Ask the user to {WhereToUpload(ticket)}, sign in to Squid as themselves if asked, and choose the file before {ticket.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC. Then call {McpTools.WaitUpload} with ticketId {ticket.TicketId} until it is Uploaded, and tell the user what happens.";

    /// <summary>What to do with an upload ticket's status: recommend recipes for the stored version, or wait on, or tell the user why it stopped.</summary>
    public static string ForUpload(PackageUploadTicketStatusDto upload)
    {
        if (upload.State == PackageUploadTicketState.Uploaded) return $"The file is stored as {upload.PackageId} version {upload.Version}. Call {McpTools.RecommendRecipes} with packageId {upload.PackageId} and version {upload.Version}.";

        if (upload.IsExpired) return $"The upload link expired before a file was stored{Why(upload)}. Prepare a new one: {ResendUpload}";

        if (upload.IsUploading) return $"The file is being uploaded now: call {McpTools.WaitUpload} again with ticketId {upload.TicketId}.";

        if (upload.State == PackageUploadTicketState.Failed) return $"The last upload failed or was refused ({PersonText.Line(upload.Error)}); nothing was stored. Tell the user: they can choose the file again on the same page until {upload.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC. Then call {McpTools.WaitUpload} again with ticketId {upload.TicketId}.";

        return $"No file has arrived yet. Remind the user to choose it on the upload page before {upload.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC, then call {McpTools.WaitUpload} again with ticketId {upload.TicketId}.";
    }

    private static string Why(PackageUploadTicketStatusDto upload) => upload.Error == null ? string.Empty : $" ({PersonText.Line(upload.Error)})";

    // A full link when Squid knows its own address; otherwise the page's path in Squid, and why there is no full link.
    private static string WhereToUpload(PackageUploadTicketDto ticket) => McpToolInvoker.IsWebLink(ticket.PageUrl) ? $"open {ticket.PageUrl}" : $"open Squid in their browser at {ticket.PageUrl} (Squid cannot give a full link: {McpToolResults.ExternalUrlMissing})";

    private static string ForTask(ServerTaskSummaryDto task) => task.IsCompleted ? Finished(task.State) : $"The task is {task.State}: follow it with squid_wait_task (taskId {task.Id}) and tell the user what it is doing.";

    // Lines left over come first (the next call answers at once); a task waiting for a person will not move on its own.
    private static string ForProgress(ServerTaskProgressUpdateDto update)
    {
        if (update.HasMoreLines) return $"More lines follow: call squid_wait_task again with {CursorOf(update)}.";

        if (update.IsCompleted) return Finished(update.State);

        if (update.HasPendingInterruptions) return $"The task waits for a person (a manual intervention or a failure to decide): read what it asks with {McpTools.ListInterruptions} (taskId {update.TaskId}), tell the user its instructions and options and ask them to answer it in Squid (you cannot), then call squid_wait_task again with {CursorOf(update)}.";

        if (IsPaused(update.State)) return $"The task is paused and will not move until a person resumes it in Squid (or the server resumes it after a restart): tell the user. Wait less often: call squid_wait_task again with {CursorOf(update)} and waitSeconds 25 only while the user wants you to follow it.";

        return $"Tell the user what the task is doing, then call squid_wait_task again with {CursorOf(update)}.";
    }

    private static string ForStartedUpgrades(List<UpgradeMachineResponseData> upgrades) => $"The upgrade was sent; the agent reports how it goes and restarts in the middle. Follow each with {McpTools.WaitUpgrade}: {string.Join("; ", upgrades.Select(u => UpgradeArguments(u.MachineId, u.PreviousStartedAt)))}. Tell the user what happens.";

    private static string UpgradeArguments(int machineId, DateTimeOffset? after) => after == null ? $"machineId {machineId}" : $"machineId {machineId}, afterStartedAt {after:O}";

    // An agent can fall silent for good, so whoever waits is told when to stop.
    private static string ForUpgrade(MachineUpgradeProgressDto upgrade)
    {
        var again = $"call {McpTools.WaitUpgrade} again with {UpgradeArguments(upgrade.MachineId, upgrade.AfterStartedAt)}";

        return upgrade.State switch
        {
            MachineUpgradeState.Finished => $"The upgrade ended: {upgrade.Status}. Tell the user how it went (detail and steps say why when it failed); do not wait for it again.",
            MachineUpgradeState.NotReported => $"The agent has reported no {(upgrade.AfterStartedAt == null ? string.Empty : "later ")}upgrade. If one was started just now, {again}; after a few more tries stop and tell the user: it may never have begun, or the agent is too old to report it ({McpTools.ListTargets} shows the target's health).",
            _ => $"Tell the user what the upgrade is doing, then {again}. If the steps and updatedAt stay the same for several minutes, tell the user the agent has gone silent and stop."
        };
    }

    // A queued import leaves the session Validated until it begins.
    private static bool IsImported(OctopusImportSessionDto session) => session?.State is OctopusImportSessionState.Validated or OctopusImportSessionState.Importing;

    private static string ImportArguments(Guid sessionId, Guid? after) => after == null ? $"sessionId {sessionId}" : $"sessionId {sessionId}, afterAttemptId {after}";

    private static string ForImport(OctopusImportRunDto import)
    {
        var again = $"call {McpTools.WaitImport} again with {ImportArguments(import.SessionId, import.AfterAttemptId)}";

        return import switch
        {
            { State: OctopusImportRunState.Finished, SessionState: OctopusImportSessionState.Succeeded } => "The import ended well. Tell the user how many items ended in each way, and that missingSecrets, when there are any, must be filled in by a person; do not wait for it again.",
            { State: OctopusImportRunState.Finished, SessionState: OctopusImportSessionState.Validated } => $"Nothing was imported (problems say why) and the session can be imported again as it is. Tell the user and ask before you confirm it again; then follow that attempt with {McpTools.WaitImport}: {ImportArguments(import.SessionId, import.FailedAttemptId)}.",
            { State: OctopusImportRunState.Finished } => $"The import ended: {import.SessionState}. Tell the user why (problems); do not wait for it again.",
            { State: OctopusImportRunState.NotStarted } => $"Nothing is being imported. If the import was confirmed just now, {again}; after a few more tries stop and tell the user.",
            _ => $"Tell the user how far the import is, then {again}."
        };
    }

    // Answering is a person's: the submit is human-only, whatever the agent's key may do.
    private static string ForInterruptions(PagedResult<InterruptionDto> interruptions) => interruptions.Items.Count == 0 ? "Nothing waits for a person now: follow the task with squid_wait_task." : $"Only a person answers these, in Squid (on the deployment's page); you cannot. Tell the user each one's instructions and options{(interruptions.Items.Any(i => i.ResponsibleTeams is { Count: > 0 }) ? " and that a member of its responsible teams must answer it" : string.Empty)}, then follow the task with squid_wait_task.";

    private static bool IsPaused(string state) => string.Equals(state, Squid.Core.Services.Deployments.ServerTask.TaskState.Paused, StringComparison.OrdinalIgnoreCase);

    private static string CursorOf(ServerTaskProgressUpdateDto update) => update.NextSequenceNumber is { } cursor ? $"afterSequenceNumber {cursor}" : "no afterSequenceNumber";

    private static string Finished(string state) => $"The task finished: {state}. Tell the user how it ended (the log lines say why when it failed); do not wait for it again.";

    /// <summary>What to do with a plan just previewed: fix its blockers, or apply it (a High plan only once a person confirms it).</summary>
    public static string ForPlan(PlanDto plan)
    {
        if (plan.SecretsNeeded.Count > 0) return EnterSecrets(plan);

        if (plan.Token == null) return $"Nothing changed. The plan has blockers (see each operation's blockers): fix the operations and preview again. {ForBlockers(plan)}".TrimEnd();

        var apply = $"Nothing changed yet. To apply it, call squid_apply_plan with the arguments in {McpToolResults.ApplyWithProperty}, exactly as given, before {plan.ExpiresAt?.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";

        return plan.RequiresConfirmation ? $"{apply} The plan is {plan.Risk} risk: a person must confirm it, and squid_apply_plan will say how." : apply;
    }

    // One line per kind of blocker, in the order they first appear.
    private static string ForBlockers(PlanDto plan)
    {
        var codes = plan.Operations.SelectMany(o => o.Blockers).Select(b => b.Code).Where(c => c != null).Distinct();

        return string.Join(" ", codes.Select(c => $"{c}: {ForKind(c) ?? Rows[PlanIssueCodes.Rejected]}"));
    }

    /// <summary>A plan that waits for secrets: a person enters each on its Squid page, never in the conversation.</summary>
    public static string EnterSecrets(PlanDto plan) => $"Nothing changed. The plan needs {plan.SecretsNeeded.Count} secret(s) that a person enters in Squid, never in this conversation: ask the user to {WhereToEnter(plan)} and enter it there. Do not ask them for the value. Once they say they did, call squid_preview_plan with the arguments in {McpToolResults.PreviewAgainWithProperty}.";

    // A full link when Squid knows its own address; otherwise the page's path in Squid, and why there is no full link.
    private static string WhereToEnter(PlanDto plan)
    {
        var pages = string.Join(", ", plan.SecretsNeeded.Select(n => $"{n.Url} ({PersonText.Value(n.Label)}, slot {n.SlotId})"));

        return plan.SecretsNeeded.All(n => McpToolInvoker.IsWebLink(n.Url)) ? $"open {pages}" : $"open Squid in their browser at {pages} (Squid cannot give a full link: {McpToolResults.ExternalUrlMissing})";
    }

    public const string UseASecretSlot = "Never put a secret in a tool argument: where a password, key or token goes, put {\"$secret\":\"new\",\"label\":\"<what it is>\"} and Squid asks the user for it on its own page (or {\"$secret\":\"generate\"} to have Squid make one up). Call again without the value.";

    // The resend path: the agent shows the summary to the person, and applies only on their yes.
    private static string ConfirmFirst(PlanConfirmationRequiredException exception) => exception?.Confirmation.OnlyInSquid == true ? ApproveInSquid : $"Show this summary to the user and ask them whether to apply the plan. Only if they confirm, call squid_apply_plan again with the same arguments and confirmedPlanId \"{exception?.Confirmation.PlanId}\". If they do not, do not apply it.";

    private static string ForErrorKind(SquidResponse envelope, Exception exception) => ForKind(envelope.ErrorKind, exception);

    /// <summary>
    /// The line for an error kind (<c>errorKind</c> of a failed call) or a plan issue code (a blocker's <c>code</c>; a refused apply answers it as
    /// its error kind); null for a kind that has none, which a guard test keeps from happening: every kind and code Squid can answer has a row.
    /// </summary>
    public static string ForKind(string kind, Exception exception = null) => kind switch
    {
        null => null,
        PlanConfirmationRequiredException.ErrorKind => ConfirmFirst(exception as PlanConfirmationRequiredException),
        IdempotentRequestInFlightException.ErrorKind or PlanApplyInProgressException.ErrorKind => $"Wait {SquidErrorResponses.RetryAfterSeconds(exception) ?? 1}s, then call again with the same arguments.",
        _ => Rows.GetValueOrDefault(kind)
    };

    private const string ResendUpload = "Call squid_prepare_package_upload again (with a new idempotencyKey when the URL was used) and run the new curl at once (or, without a shell, send the person to its new pageUrl).";

    private const string NewEnrollmentTicket = "The enrollment ticket cannot enroll this target (expired, already used, or no longer valid): plan a new one with squid_plan_enroll_target, apply it once the user confirms, and run its new install command.";

    private const string MeasureAgain = "The file sent is not the one the ticket names: measure the exact file again (wc -c, sha256sum), ask for a new URL with its size and sha256, and upload that file.";

    private const string PutANewSlot = "Put {\"$secret\":\"new\",\"label\":\"<what it is>\"} back where the slot was and preview again; the user enters the secret on its new page.";

    private const string TooManySecretsWaiting = "The user has too many secrets waiting to be entered: ask them to enter the open ones (or let them expire), then preview again.";

    private const string ResumeOctopusImport = "The Octopus import can go on: call the same import operation again in a moment, for the same session.";

    private const string NewOctopusKey = "The Octopus API key cannot do this (the message says why): ask the user for another key, then call again for the same session.";

    private const string FixOctopusServer = "Ask the user to check the Octopus server address and space, then call again.";

    private const string NewOctopusSession = "This Octopus import session cannot go on: start a new import session.";

    private const string AdministratorFix = "An administrator must fix this on the Squid server (the message names the limit, disk or certificate); tell the user, and do not retry.";

    /// <summary>The fixed lines, by error kind or plan issue code (one string may be both: an Octopus import's NotFound and a plan's NotFound share a row).</summary>
    private static readonly IReadOnlyDictionary<string, string> Rows = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // The AI-agent gate and plans
        [HumanOnlyOperationException.ErrorKind] = TellTheUser,
        [FailureAdviceTextChangedException.ErrorKind] = TellTheUser,
        [NotAvailableToAiAgentsException.ErrorKind] = TellTheUser,
        [InteractiveSessionRequiredException.ErrorKind] = TellTheUser,
        [AiAgentAccessDisabledException.ErrorKind] = "AI agents are disabled in this space; tell the user, and do not retry.",
        [AiAgentWritesDisabledException.ErrorKind] = "AI agents may only read in this space; tell the user, and do not retry the change.",
        [AiAgentSpaceUnresolvedException.ErrorKind] = "Pass spaceId (squid_get_context lists your spaces), then call again.",
        [PlanRequiredException.ErrorKind] = PreviewFirst,
        [IdempotencyKeyRequiredException.ErrorKind] = PreviewFirst,
        [OperationChangesStateException.ErrorKind] = PreviewFirst,
        [PlanDriftedException.ErrorKind] = PreviewAgain,
        [PlanExpiredException.ErrorKind] = PreviewAgain,
        [AssistantOperationNotAllowedException.ErrorKind] = TellTheUser,
        [AssistantProtectedEnvironmentException.ErrorKind] = TellTheUser,
        [PlanRejectedException.ErrorKind] = "The person rejected this plan, so it cannot be applied. Tell the user; only if they still want it, preview the plan again.",
        [PlanRequestMismatchException.ErrorKind] = PreviewAgain,
        [PlanTokenInvalidException.ErrorKind] = PreviewAgain,
        [PlanApprovalNotFoundException.ErrorKind] = TellTheUser,
        [PlanApprovalExpiredException.ErrorKind] = TellTheUser,
        [PlanApprovalAlreadyDecidedException.ErrorKind] = TellTheUser,
        [McpRequestStateInvalidException.ErrorKind] = "The confirmation could not be verified (it expired, or was for another plan or caller) and nothing ran; call squid_apply_plan again with the same arguments to ask again.",
        [IdempotencyKeyReusedException.ErrorKind] = "This idempotencyKey was already used for a different apply; send a new idempotencyKey for a new apply.",
        [IdempotencyKeyInvalidException.ErrorKind] = "The idempotencyKey is malformed (the message says why): send a valid one, or none, and call again.",

        // Plan issue codes
        [PlanIssueCodes.PermissionDenied] = "Your key lacks a permission this needs (the blocker's errorKind names it); tell the user, and do not retry.",
        [PlanIssueCodes.CrossSpaceAccessDenied] = "This reaches into a space you cannot use: work in one of your spaces (squid_get_context lists them), or tell the user.",
        [PlanIssueCodes.ReferencesOutsideSpace] = "An id names something in another space: use ids from this space (the list tools find them), then call again.",
        [PlanIssueCodes.SpaceMismatch] = "Send every operation of a plan to one space: fix spaceId or the ids, then preview again.",
        [PlanIssueCodes.ValidationFailed] = "Fix the named field as squid_describe_operation shows it (for a step's actions, as squid_describe_step_type shows them), then preview again.",
        [PlanIssueCodes.NotFound] = "Check the id with a list or search tool, then call again.",
        [PlanIssueCodes.Conflict] = "The state changed under you; read it again before you retry.",
        [PlanIssueCodes.Rejected] = "Squid refused this; the message says why. Fix the cause or tell the user; do not retry blindly.",
        [PlanIssueCodes.UnknownOperation] = "Find the operation id with squid_search_operations, then call again.",
        [PlanIssueCodes.OperationNotPlannable] = "This operation cannot be called by an agent; find another with squid_search_operations.",
        [PlanIssueCodes.ReadsAreNotPlanned] = "A plan holds changes only: call this read with squid_call_read instead.",
        [PlanIssueCodes.InvalidBody] = "Fix the arguments (squid_describe_operation shows them), then call again.",
        [PlanIssueCodes.MissingRouteValue] = "Fix the arguments (squid_describe_operation shows them), then call again.",
        [PlanIssueCodes.InvalidReference] = "A {\"$ref\": \"<ref>\", \"path\": \"<JSON pointer>\"} must name an EARLIER operation's ref and a path into its result (squid_describe_operation's dataSchema), such as \"/id\"; fix it and preview again.",
        [PlanIssueCodes.UnresolvedReference] = "Nothing to fix: this field waits for an earlier operation's result and is checked when the plan is applied.",
        [PlanIssueCodes.ReleaseNotFound] = "Find the release with squid_list_releases (the project's releases, filtered by version); never guess a releaseId. Or plan a new release first.",
        [PlanIssueCodes.ReleaseVersionMismatch] = "The releaseId is a release of another version than the one the user named: use the release the message names for that version (squid_list_releases finds it by version), then preview again. If the project has no release of that version, tell the user, and plan it first only if they want it; never deploy another version in its place.",
        [PlanIssueCodes.EnvironmentNotFound] = "Check the environment id with squid_list_environments, then preview again.",
        [PlanIssueCodes.EnvironmentNotAllowedByLifecycle] = "The lifecycle does not let this release reach that environment yet: ask the user for another environment; do not change the lifecycle unasked.",
        [PlanIssueCodes.DeploymentBlocked] = "Squid would refuse this deployment (the message says why); explain it to the user.",
        [PlanIssueCodes.PreviewFailed] = "The operation's checks could not run on the server; report the message to the user, and do not retry blindly.",
        [PlanIssueCodes.PromptedVariableMissing] = "Ask the user for each named prompted variable's value (its label says what it is), then preview again with it in formValues by variable name; a sensitive one goes in sensitiveFormValues as {\"$secret\": \"new\", \"label\": \"<its label>\"} and the user enters it in Squid: never ask for that value in the conversation.",
        [PlanIssueCodes.AmbiguousProperty] = "A property is named twice in spellings that differ only by case: name each property once, then call again.",

        // Secrets
        [PlanIssueCodes.SecretNeeded] = "A person must enter a secret in Squid: follow secretsNeeded and, once they say they did, preview again with previewAgainWith.",
        [PlanIssueCodes.SecretNotAllowed] = "Put {\"$secret\": …} only where a password, key or token goes (squid_describe_operation marks secret fields); put other values in as they are, then call again.",
        [PlanIssueCodes.SecretSlotUnavailable] = PutANewSlot,
        [SecretSlotClosedException.ErrorKind] = PutANewSlot,
        [PlanIssueCodes.RevealNeedsAPerson] = "This call makes a value only a person may see (a new API key), and your key belongs to an account that cannot sign in to view it. Ask the user to do it in Squid themselves, or to give you a key of their own.",
        [PlanIssueCodes.SecretReference] = "A reference may not copy a secret (a new API key, a password) from an earlier operation's result. Leave that value out, or put {\"$secret\":\"new\",\"label\":\"<what it is>\"} there so the user enters it, then preview again.",
        [SecretRevealClosedException.ErrorKind] = "The value was already shown to the user once, or its time ran out; it is never shown again. If they still need it, plan the change that made it again (a new API key).",
        [SecretSlotLimitReachedException.ErrorKind] = TooManySecretsWaiting,
        [SecretInPlainArgumentException.ErrorKind] = UseASecretSlot,

        // Publishing
        [PlanIssueCodes.PackageNotFound] = "That package version is not stored: check packageId and version against the upload's answer, or upload it again.",
        [PlanIssueCodes.BuiltInFeedNotFound] = "The space has no built-in feed: tell the user; an administrator must add one.",
        [PlanIssueCodes.RecipeUnknown] = "Use a recipe kind that squid_recommend_recipes lists, then preview again.",
        [PlanIssueCodes.NoRecipeFits] = "Pass recipeKind from the kinds squid_recommend_recipes lists, upload again if the version was never inspected, or build the steps yourself (squid_list_step_types).",
        [PlanIssueCodes.InputInvalid] = "Fix the named input as the recipe's inputs describe it (squid_recommend_recipes), or ask the user, then preview again.",
        [PlanIssueCodes.RecipeTargetMismatch] = "The recipe does not run on the targets this publish deploys to (the message names one that does, if any): preview again with that recipeKind, or ask the user which targets to use; do not change targets unasked.",
        [PlanIssueCodes.PublicValuesNotConfirmed] = "The build would make the named values readable for everybody. Never decide that yourself: show the user the names and files and suggest removing what is private. Only if they say a value may be public, preview again with confirmedPublicNames and the version's packageSha256, and apply without confirming: the user approves the plan in Squid.",
        [PlanIssueCodes.PackageScriptsNotRun] = "An app never runs the package's PreDeploy or PostDeploy scripts (the message names them). Tell the user. If the app works without them, or their work moved into the app's own start, preview again with withoutPackageScripts true; if it needs them on the target, deploy the package with a project of its own and a \"Deploy a Package\" step instead.",
        [PlanIssueCodes.StepsChangedByHand] = "Somebody changed the steps of this app in Squid, and this version would replace them (the message names the steps, not what was changed). Tell the user and let them decide. To keep the steps, preview again with steps keep. To have Squid make them again, which loses the changes, preview again with steps replace and the stepsSha256 the message gives, and apply without confirming: the user approves the plan in Squid.",
        [PlanIssueCodes.ReleaseWithoutSettings] = "This version was published before without what is asked for now (the message says what), and its release stays as it is. Uploading the same files again gives the same version, unless you name a version of your own: do that with squid_prepare_package_upload and publish that one, or tell the user that Publish on the app's page does it by itself.",
        [PlanIssueCodes.TargetRolesConflict] = "The app's process already targets other roles: use one of those, or ask the user; do not change the process unasked.",

        // Releases
        [PlanIssueCodes.ReleaseVersionRequired] = "The channel has no release to count on from: ask the user for the version (for a first release, suggest 1.0.0), then preview again with version.",
        [PlanIssueCodes.ReleaseVersionExists] = "The channel already has a release of this version (the message says which one): if the user wants to deploy that version, deploy that release (squid_plan_deploy with its id and releaseVersion); do not create it again. Otherwise ask the user for a new version.",
        [PlanIssueCodes.PackageVersionNotFound] = "Squid read the step's feed but found no version it may choose (none, only tags that are not versions, or none the channel's rules allow; the message says which): ask the user which version to use and pass it in selectedPackages, or, for the built-in feed, upload one with squid_prepare_package_upload; do not change the channel's rules unasked.",
        [PlanIssueCodes.FeedUnreachable] = "Squid could not read the step's feed (the message names the HTTP error or why): its address or credentials are wrong, or it is down. Tell the user, and do not retry until they fixed it; if they name a version, pass it in selectedPackages.",
        [PlanIssueCodes.ChannelRuleViolation] = "A package version breaks the channel's version rules: pick an allowed version in selectedPackages, or ask the user; do not change the rules unasked.",

        // The in-product assistant's conversations and settings (a person's own web client; an agent meets them only through a mistaken call)
        [AssistantNotEnabledException.ErrorKind] = TellTheUser,
        [AssistantRunActiveException.ErrorKind] = "The assistant is still answering in this conversation: wait for its run to finish or cancel it, then send again.",
        [AssistantTooManyRunsException.ErrorKind] = "The user already has the most assistant answers in progress that are allowed at once: tell the user to wait for one to finish or cancel one; do not retry.",
        [AssistantSpaceDisabledException.ErrorKind] = "AI agents are disabled in this space, so the assistant is too; tell the user, and do not retry.",
        [AssistantSpaceNotAccessibleException.ErrorKind] = "The user is not a member of this space: tell the user, and do not retry.",
        [AssistantSpaceRequiredException.ErrorKind] = "Pass spaceId (or the X-Space-Id header), then call again.",
        [AssistantConversationNotFoundException.ErrorKind] = "There is no such conversation of this user: list the conversations for the space and use one of those ids.",
        [AssistantRunNotFoundException.ErrorKind] = "There is no such run in this conversation: read the conversation for its runs and use one of those ids.",
        [AssistantMessageInvalidException.ErrorKind] = "The message is empty or too long (the message says which): send a valid one.",
        [AssistantModelFormatNotFoundException.ErrorKind] = "The assistant has no such model format: list the formats and use one of them.",
        [AssistantModelSettingsInvalidException.ErrorKind] = "The model settings are not valid (the message says why): correct them, then save again.",
        [AssistantModelKeyNeedsReentryException.ErrorKind] = "The endpoint moved to another host, so its API key must be typed again: ask the user for it, do not reuse the old one.",
        [AssistantModelNotTestedException.ErrorKind] = "Run the connection test for exactly these settings, then save again.",
        [AssistantModelSettingsConcurrentChangeException.ErrorKind] = "The settings changed at the same moment: read them again, then retry.",

        // "My computer": a person's own paired computers and the runner protocol (a person's web client and the runner; an agent meets them only through a mistaken call)
        [RunnerPairingInvalidException.ErrorKind] = TellTheUser,
        [RunnerPairingRateLimitedException.ErrorKind] = TellTheUser,
        [RunnerRevokedException.ErrorKind] = TellTheUser,
        [RunnerTokenInvalidException.ErrorKind] = TellTheUser,
        [AssistantRunTokenInvalidException.ErrorKind] = TellTheUser,
        [RunnerTextTooLongException.ErrorKind] = TellTheUser,
        [RunnerLimitReachedException.ErrorKind] = TellTheUser,
        [RunnerNotFoundException.ErrorKind] = "There is no such computer of this user: list the user's computers and use one of those ids.",
        [AssistantLocalEnginesDisabledException.ErrorKind] = TellTheUser,
        [AssistantEngineInvalidException.ErrorKind] = "The engine cannot be used (the message says why): list the user's computers and pick a ready harness, or start the conversation without an engine.",

        // Live streams (the plugin's command line and a person's web client; an agent meets this only through a mistaken call)
        [LiveStreamLimitReachedException.ErrorKind] = "The user already follows the most things live that one person may: read the task with squid_wait_task instead.",

        // Two-factor authentication and authentication policy (interactive human sign-in and administration)
        [TwoFactorErrorKinds.TwoFactorRequired] = TellTheUser,
        [TwoFactorErrorKinds.SessionRevoked] = TellTheUser,
        [MfaChallengeInvalidException.ErrorKind] = TellTheUser,
        [MfaChallengeExpiredException.ErrorKind] = TellTheUser,
        [MfaChallengeLockedException.ErrorKind] = TellTheUser,
        [MfaVerificationFailedException.ErrorKind] = TellTheUser,
        [MfaRateLimitedException.ErrorKind] = TellTheUser,
        [MfaMasterKeyRequiredException.ErrorKind] = AdministratorFix,
        [MfaNotEnrolledException.ErrorKind] = TellTheUser,
        [MfaAlreadyEnrolledException.ErrorKind] = TellTheUser,
        [MfaDisableForbiddenByPolicyException.ErrorKind] = TellTheUser,
        [MfaUnsupportedFactorException.ErrorKind] = TellTheUser,
        [MfaNotSupportedForAccountException.ErrorKind] = TellTheUser,
        [MfaSelfResetNotAllowedException.ErrorKind] = TellTheUser,
        [AuthenticationSettingsConcurrentChangeException.ErrorKind] = "Authentication settings changed at the same moment: read them again, then retry.",

        // Package uploads
        [PackageUploadTicketExpiredException.ErrorKind] = ResendUpload,
        [PackageUploadTicketUsedException.ErrorKind] = ResendUpload,
        [PackageUploadTicketInvalidException.ErrorKind] = ResendUpload,
        [PackageUploadSizeMismatchException.ErrorKind] = MeasureAgain,
        [PackageUploadDigestMismatchException.ErrorKind] = MeasureAgain,
        [PackageUploadSignInRequiredException.ErrorKind] = "This upload link names no file, so only the person who asked for it, signed in to Squid, can upload with it: tell the user to open its pageUrl, sign in as themselves and choose the file.",
        [PackageUploadDeclarationMissingException.ErrorKind] = "This upload link names no file (page mode): send the file on its pageUrl, or, from a shell, ask for a new URL with the file's sizeBytes and sha256 and run its curl.",

        // Target enrollment tickets (an installer meets the first five; the agent that planned the ticket, the last)
        [TargetEnrollmentTicketExpiredException.ErrorKind] = NewEnrollmentTicket,
        [TargetEnrollmentTicketUsedException.ErrorKind] = NewEnrollmentTicket,
        [TargetEnrollmentTicketInvalidException.ErrorKind] = NewEnrollmentTicket,
        [TargetEnrollmentTicketRevokedException.ErrorKind] = "A person revoked this enrollment ticket: do not work around it; tell the user, and plan a new ticket only if they ask.",
        [TargetEnrollmentOutsideTicketException.ErrorKind] = "The registration asked for something the ticket does not cover (the message names it): run the install command exactly as Squid gave it, or plan a new ticket with what the target needs.",
        [TargetEnrollmentServerUrlMissingException.ErrorKind] = "Squid does not know the address targets reach it at: ask the user for it and pass serverUrl (and serverCommsUrl for a polling target), then preview again.",

        // Octopus imports (NotFound and Rejected share the plan rows above)
        [nameof(OctopusRestErrorKind.Unreachable)] = ResumeOctopusImport,
        [OctopusImportErrorKinds.Concurrency] = ResumeOctopusImport,
        [nameof(OctopusRestErrorKind.Unauthorized)] = NewOctopusKey,
        [OctopusImportErrorKinds.KeyRestricted] = NewOctopusKey,
        [OctopusImportErrorKinds.KeyUserMismatch] = NewOctopusKey,
        [nameof(OctopusRestErrorKind.NotOctopus)] = FixOctopusServer,
        [nameof(OctopusRestErrorKind.Denied)] = FixOctopusServer,
        [OctopusImportErrorKinds.ServerMismatch] = FixOctopusServer,
        [OctopusImportErrorKinds.SessionNotFound] = NewOctopusSession,
        [OctopusImportErrorKinds.SessionStateConflict] = NewOctopusSession,
        [OctopusImportErrorKinds.SessionExpired] = NewOctopusSession,
        [OctopusImportErrorKinds.NotServerSource] = NewOctopusSession,
        [OctopusImportErrorKinds.StagingLost] = NewOctopusSession,
        [nameof(OctopusRestErrorKind.TooLarge)] = AdministratorFix,
        [nameof(OctopusRestErrorKind.Tls)] = AdministratorFix,
        [OctopusImportErrorKinds.Storage] = AdministratorFix,
        [OctopusImportErrorKinds.ProjectSelection] = "Choose the projects again (the message says what was wrong), then call again.",
        [OctopusImportErrorKinds.ProjectSelectionBeyondRead] = "The session already reads its chosen projects: to add others, connect again in a new session."
    };

    private static string ForStatus(SquidResponse envelope) => envelope.Code switch
    {
        HttpStatusCode.Forbidden when envelope.MissingPermission == nameof(Permission.FeedEdit) => $"Your key lacks the FeedEdit permission (roles that grant it: {string.Join(", ", envelope.SuggestedRoles ?? [])}). To upload the next version of an app the user may change, call {McpTools.PrepareAppUpload} with its projectId instead; otherwise tell the user, and do not retry.",
        HttpStatusCode.Forbidden when envelope.MissingPermission != null => $"Your key lacks the {envelope.MissingPermission} permission (roles that grant it: {string.Join(", ", envelope.SuggestedRoles ?? [])}); tell the user, and do not retry.",
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "You are not allowed to do this; tell the user, and do not retry.",
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => envelope.FieldErrors is { Count: > 0 } errors ? $"Fix {string.Join(", ", errors.Select(e => McpFieldPaths.Of(e.Field)))} (JSON pointers into what you sent), then call again." : "Fix the arguments, then call again.",
        HttpStatusCode.NotFound => "Check the id with a list or search tool, then call again.",
        HttpStatusCode.Conflict => "The state changed under you; read it again before you retry.",
        _ => "Squid failed on the server; do not retry blindly, tell the user."
    };
}
