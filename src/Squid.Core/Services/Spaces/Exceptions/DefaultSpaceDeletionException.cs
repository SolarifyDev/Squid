using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Spaces.Exceptions;

/// <summary>Thrown when the default space is to be deleted. An <see cref="InvalidOperationException"/> with the message legacy routes always answered; canonical routes answer 409.</summary>
public sealed class DefaultSpaceDeletionException() : InvalidOperationException("Cannot delete the default space"), IResourceConflictException;
