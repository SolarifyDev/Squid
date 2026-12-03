namespace Squid.Message.Models.Plans;

/// <summary>
/// One problem a preview found, under a stable <see cref="Code"/> (<c>PermissionDenied</c>, <c>ValidationFailed</c>, <c>CrossSpaceAccessDenied</c>,
/// <c>ReferencesOutsideSpace</c>, <c>UnknownOperation</c> …). <see cref="Field"/> names the field a validation problem is about, and <see cref="ErrorKind"/> the missing permission of a <c>PermissionDenied</c>.
/// </summary>
public class PlanIssueDto
{
    public string Code { get; set; }

    public string ErrorKind { get; set; }

    public string Message { get; set; }

    public string Field { get; set; }
}
