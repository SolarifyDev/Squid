namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>One message names resources of more than one space; a message acts in one space only.</summary>
public sealed class ResourcesInSeveralSpacesException(IReadOnlyCollection<int> spaceIds) : ResourceNotFoundException
{
    public IReadOnlyCollection<int> SpaceIds { get; } = spaceIds;
}
