using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.OctopusImport.Exceptions;

public class OctopusImportSessionNotFoundException : Exception, IResourceNotFoundException
{
    public OctopusImportSessionNotFoundException(Guid sessionId)
        : base($"Octopus import session '{sessionId}' was not found.")
    {
        SessionId = sessionId;
    }

    public Guid SessionId { get; }
}
