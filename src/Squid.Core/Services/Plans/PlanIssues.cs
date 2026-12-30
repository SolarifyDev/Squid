using FluentValidation;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>The stable codes of what a preview reports. Clients branch on these, so they never change once published.</summary>
public static class PlanIssueCodes
{
    public const string PermissionDenied = "PermissionDenied";

    public const string CrossSpaceAccessDenied = "CrossSpaceAccessDenied";

    public const string HumanOnlyOperation = HumanOnlyOperationException.ErrorKind;

    public const string InteractiveSessionRequired = InteractiveSessionRequiredException.ErrorKind;

    public const string AiAgentAccessDisabled = AiAgentAccessDisabledException.ErrorKind;

    public const string AiAgentWritesDisabled = AiAgentWritesDisabledException.ErrorKind;

    public const string AiAgentSpaceUnresolved = AiAgentSpaceUnresolvedException.ErrorKind;

    /// <summary>The operation makes a value only a person may see (a new API key), and the AI agent's key belongs to an account that cannot sign in to view it.</summary>
    public const string RevealNeedsAPerson = Secrets.Exceptions.RevealNeedsAPersonException.ErrorKind;

    /// <summary>The in-product assistant may not apply this operation (it may preview it).</summary>
    public const string AssistantOperationNotAllowed = AssistantOperationNotAllowedException.ErrorKind;

    /// <summary>The operation touches a protected environment, where the in-product assistant never applies a change.</summary>
    public const string AssistantProtectedEnvironment = AssistantProtectedEnvironmentException.ErrorKind;

    public const string ValidationFailed = "ValidationFailed";

    public const string ReferencesOutsideSpace = "ReferencesOutsideSpace";

    public const string NotFound = "NotFound";

    public const string Conflict = "Conflict";

    public const string Rejected = "Rejected";

    public const string UnknownOperation = "UnknownOperation";

    public const string OperationNotPlannable = "OperationNotPlannable";

    public const string ReadsAreNotPlanned = "ReadsAreNotPlanned";

    public const string InvalidBody = "InvalidBody";

    public const string MissingRouteValue = "MissingRouteValue";

    public const string SpaceMismatch = "SpaceMismatch";

    public const string InvalidReference = "InvalidReference";

    public const string UnresolvedReference = "UnresolvedReference";

    public const string ReleaseNotFound = "ReleaseNotFound";

    /// <summary>The deployment named a <c>releaseVersion</c> and its <c>releaseId</c> is a release of another version; the message names the release of the version asked for.</summary>
    public const string ReleaseVersionMismatch = "ReleaseVersionMismatch";

    public const string EnvironmentNotFound = "EnvironmentNotFound";

    public const string EnvironmentNotAllowedByLifecycle = "EnvironmentNotAllowedByLifecycle";

    public const string DeploymentBlocked = "DeploymentBlocked";

    public const string PreviewFailed = "PreviewFailed";

    /// <summary>A prompted variable the deployment would fail without (required, no value given, no default); the preview's <c>promptedVariables</c> lists them.</summary>
    public const string PromptedVariableMissing = "PromptedVariableMissing";

    /// <summary>A secret the operation needs that no person entered yet; the plan's <c>secretsNeeded</c> says where to enter it.</summary>
    public const string SecretNeeded = "SecretNeeded";

    /// <summary>A <c>{"$secret": …}</c> where no secret goes (a field that is not secret, or a route value), or one that is malformed.</summary>
    public const string SecretNotAllowed = "SecretNotAllowed";

    /// <summary>A secret slot this caller cannot use here: unknown, another caller's or another space's, expired, or already used.</summary>
    public const string SecretSlotUnavailable = "SecretSlotUnavailable";

    /// <summary>The person has too many secrets waiting to be entered; nothing new is asked for until some are entered or expire.</summary>
    public const string SecretSlotLimitReached = "SecretSlotLimitReached";

    /// <summary>An AI agent wrote a secret value itself where only a <c>{"$secret": …}</c> may go; the value has passed through the model.</summary>
    public const string SecretInPlainArgument = "SecretInPlainArgument";

    /// <summary>A reference points at a secret of an earlier operation's result (a new API key): a plan never copies one into another operation.</summary>
    public const string SecretReference = "SecretReference";

    /// <summary>The body names one property twice, its spellings differing only by case: which one binds is not what a check reads.</summary>
    public const string AmbiguousProperty = "AmbiguousProperty";

    public const string PackageNotFound = "PackageNotFound";

    public const string RecipeUnknown = "RecipeUnknown";

    public const string NoRecipeFits = "NoRecipeFits";

    public const string InputInvalid = "InputInvalid";

    /// <summary>Values that look private would become public; a person has to confirm each by name.</summary>
    public const string PublicValuesNotConfirmed = Publishing.Exceptions.PublicValuesNotConfirmedException.ErrorKind;

    /// <summary>The package has scripts an app never runs, and the publish does not say <c>withoutPackageScripts</c>; the message names them.</summary>
    public const string PackageScriptsNotRun = Publishing.Exceptions.PackageScriptsNotRunException.ErrorKind;

    /// <summary>A person changed the app's steps and this version would replace them; the publish says <c>steps</c> keep, or a person approves <c>replace</c>.</summary>
    public const string StepsChangedByHand = Publishing.Exceptions.StepsChangedByHandException.ErrorKind;

    /// <summary>The version was published before without what is asked for now, and that stays as it is; the message says what is missing.</summary>
    public const string ReleaseWithoutSettings = Publishing.Exceptions.ReleaseWithoutSettingsException.ErrorKind;

    public const string TargetRolesConflict = "TargetRolesConflict";

    /// <summary>The chosen publish recipe runs on no kind of target the publish would deploy to.</summary>
    public const string RecipeTargetMismatch = "RecipeTargetMismatch";

    public const string BuiltInFeedNotFound = "BuiltInFeedNotFound";

    /// <summary>A release without a version, where none can be worked out from the channel's latest release.</summary>
    public const string ReleaseVersionRequired = "ReleaseVersionRequired";

    /// <summary>The channel already has a release of this version.</summary>
    public const string ReleaseVersionExists = "ReleaseVersionExists";

    /// <summary>A package step of a release with no version selected, whose feed holds none the channel's version rules allow.</summary>
    public const string PackageVersionNotFound = "PackageVersionNotFound";

    /// <summary>A package step of a release with no version selected, whose feed could not be read.</summary>
    public const string FeedUnreachable = "FeedUnreachable";

    /// <summary>A package version of a release that the channel's version rules refuse.</summary>
    public const string ChannelRuleViolation = "ChannelRuleViolation";
}

/// <summary>
/// Turns what refused a message in the pipe into preview issues under a stable code: one issue per field for a validation failure, one issue
/// otherwise. A validation failure on a field that refers to an earlier result is not a blocker but deferred: the field only holds a placeholder.
/// </summary>
public static class PlanIssues
{
    public static (List<PlanIssueDto> Blockers, List<PlanIssueDto> Deferred) Of(Exception exception, IReadOnlyList<PlanReferenceSite> references)
    {
        if (exception is not ValidationException validation) return ([Single(exception)], []);

        var errors = validation.Errors?.ToList() ?? [];

        if (errors.Count == 0)
            return ([new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Message = validation.Message }], []);

        var issues = errors.Select(e => (Issue: new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Field = e.PropertyName, Message = e.ErrorMessage }, Deferred: PlanReferences.IsAbout(references, e.PropertyName))).ToList();

        return (issues.Where(i => !i.Deferred).Select(i => i.Issue).ToList(), issues.Where(i => i.Deferred).Select(i => i.Issue).ToList());
    }

    /// <summary>The blocker of an operation whose own checks could not run. What failed stays in the server log: it may name internals.</summary>
    public static PlanIssueDto PreviewFailed(string message) => new() { Code = PlanIssueCodes.PreviewFailed, Message = $"The checks of {message} could not run; it cannot be planned until they can. The server log has the details." };

    /// <summary>The one issue of an exception that is not a validation failure: its code by kind (<see cref="PlanIssueCodes.Rejected"/> when no kind fits) and its message.</summary>
    public static PlanIssueDto Single(Exception exception) => new() { Code = CodeOf(exception), ErrorKind = ErrorKindOf(exception), Message = MessageOf(exception) };

    // Keep missing-resource plan issues indistinguishable from cross-space ResourceNotFoundException so plans cannot act as an existence oracle.
    private static string MessageOf(Exception exception) => exception switch
    {
        ResourceNotFoundException or IResourceNotFoundException => ResourceNotFoundException.PublicMessage,
        _ => exception.Message
    };

    private static string CodeOf(Exception exception) => exception switch
    {
        PermissionDeniedException => PlanIssueCodes.PermissionDenied,
        CrossSpaceAccessDeniedException => PlanIssueCodes.CrossSpaceAccessDenied,
        HumanOnlyOperationException => PlanIssueCodes.HumanOnlyOperation,
        InteractiveSessionRequiredException => PlanIssueCodes.InteractiveSessionRequired,
        AiAgentAccessDisabledException => PlanIssueCodes.AiAgentAccessDisabled,
        AiAgentWritesDisabledException => PlanIssueCodes.AiAgentWritesDisabled,
        AiAgentSpaceUnresolvedException => PlanIssueCodes.AiAgentSpaceUnresolved,
        Secrets.Exceptions.RevealNeedsAPersonException => PlanIssueCodes.RevealNeedsAPerson,
        AssistantOperationNotAllowedException => PlanIssueCodes.AssistantOperationNotAllowed,
        AssistantProtectedEnvironmentException => PlanIssueCodes.AssistantProtectedEnvironment,
        ReferencesOutsideSpaceException => PlanIssueCodes.ReferencesOutsideSpace,
        ResourceNotFoundException or IResourceNotFoundException => PlanIssueCodes.NotFound,
        IResourceConflictException => PlanIssueCodes.Conflict,
        _ => PlanIssueCodes.Rejected
    };

    private static string ErrorKindOf(Exception exception) => exception switch
    {
        PermissionDeniedException denied => denied.Permission.ToString(),
        _ => null
    };
}
