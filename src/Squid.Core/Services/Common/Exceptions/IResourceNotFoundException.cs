namespace Squid.Core.Services.Common.Exceptions;

/// <summary>
/// Marks an exception that reports the resource a request addresses as missing. A canonical route answers it with 404; a legacy route keeps
/// whatever the exception filter maps the exception type to, so marking an existing exception changes no legacy response.
/// </summary>
public interface IResourceNotFoundException
{
}
