using FluentValidation;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.AiAgents.Exceptions;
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

        var issues = validation.Errors.Select(e => (Issue: new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Field = e.PropertyName, Message = e.ErrorMessage }, Deferred: PlanReferences.IsAbout(references, e.PropertyName))).ToList();

        return (issues.Where(i => !i.Deferred).Select(i => i.Issue).ToList(), issues.Where(i => i.Deferred).Select(i => i.Issue).ToList());
    }

    private static PlanIssueDto Single(Exception exception) => new() { Code = CodeOf(exception), ErrorKind = ErrorKindOf(exception), Message = exception.Message };

    private static string CodeOf(Exception exception) => exception switch
    {
        PermissionDeniedException => PlanIssueCodes.PermissionDenied,
        CrossSpaceAccessDeniedException => PlanIssueCodes.CrossSpaceAccessDenied,
        HumanOnlyOperationException => PlanIssueCodes.HumanOnlyOperation,
        InteractiveSessionRequiredException => PlanIssueCodes.InteractiveSessionRequired,
        ReferencesOutsideSpaceException => PlanIssueCodes.ReferencesOutsideSpace,
        ResourceNotFoundException => PlanIssueCodes.NotFound,
        IResourceConflictException => PlanIssueCodes.Conflict,
        _ => PlanIssueCodes.Rejected
    };

    private static string ErrorKindOf(Exception exception) => exception switch
    {
        PermissionDeniedException denied => denied.Permission.ToString(),
        _ => null
    };
}
