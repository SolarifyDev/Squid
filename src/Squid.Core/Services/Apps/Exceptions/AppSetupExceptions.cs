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

/// <summary>The person, the space, or all of Squid has as many runs reading a repository as they may.</summary>
public sealed class AppSetupFetchLimitReachedException(int limit, string message) : InvalidOperationException(message)
{
    public int Limit { get; } = limit;
}

/// <summary>Between the start of a run and the end of its fetch, somebody else began to use the name Squid had chosen for the package.</summary>
public sealed class AppSourcePackageTakenException(string packageId) : InvalidOperationException($"The package {packageId} is used for something else since this run was started, so nothing was stored in it. Start again, and Squid takes another name.")
{
    public string PackageId { get; } = packageId;
}

/// <summary>There is nothing to publish at the address: the folder holds no file, or only ones that were left out.</summary>
public sealed class AppSetupSourceEmptyException(IReadOnlyList<string> leftOut) : InvalidOperationException(leftOut.Count == 0 ? "There are no files at this address, so there is nothing to publish." : $"There is nothing to publish at this address: every file there looks like it holds a secret or is a link that leads out of the folder ({string.Join(", ", leftOut.Take(NamesTold))}{(leftOut.Count > NamesTold ? ", …" : string.Empty)}).")
{
    private const int NamesTold = 3;
}

/// <summary>The run is just making its deployment: it is neither before it, when it could simply end, nor after it, when the deployment could be cancelled.</summary>
public sealed class AppSetupBusyException(int setupId) : InvalidOperationException("The deployment is being made right now. Try again in a moment.")
{
    public int SetupId { get; } = setupId;
}
