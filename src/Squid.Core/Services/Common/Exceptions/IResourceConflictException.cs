namespace Squid.Core.Services.Common.Exceptions;

/// <summary>
/// Marks an exception that reports a request conflicting with the current state of the resource (a name already taken, a resource still in
/// use, a stale version, a state that does not allow the change). A canonical route answers it with 409; a legacy route keeps whatever the
/// exception filter maps the exception type to, so marking an existing exception changes no legacy response.
/// </summary>
public interface IResourceConflictException
{
}
