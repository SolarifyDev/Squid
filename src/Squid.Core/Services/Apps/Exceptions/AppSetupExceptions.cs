namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>Another run publishes the same package now. Names that run only when the caller may see it.</summary>
public sealed class AppSetupInProgressException(string packageId, int? setupId) : InvalidOperationException($"{packageId} is already being published{(setupId == null ? string.Empty : $" (run {setupId})")}. Wait until that is over, or cancel it.")
{
    public string PackageId { get; } = packageId;

    public int? SetupId { get; } = setupId;
}

/// <summary>The person, or the space, has as many runs open as they may.</summary>
public sealed class AppSetupLimitReachedException(int limit, bool ofThePerson) : InvalidOperationException(ofThePerson ? $"You already have {limit} apps being published in this space. Wait until one is over." : $"{limit} apps are already being published in this space. Wait until one is over.")
{
    public int Limit { get; } = limit;
}

/// <summary>The run is just making its deployment: it is neither before it, when it could simply end, nor after it, when the deployment could be cancelled.</summary>
public sealed class AppSetupBusyException(int setupId) : InvalidOperationException("The deployment is being made right now. Try again in a moment.")
{
    public int SetupId { get; } = setupId;
}
