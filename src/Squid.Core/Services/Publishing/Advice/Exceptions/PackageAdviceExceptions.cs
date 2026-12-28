namespace Squid.Core.Services.Publishing.Advice.Exceptions;

public sealed class PackageAdviceNotAvailableException() : InvalidOperationException("The AI cannot be asked here: no model is set up and switched on, or this space does not let AI agents in.");

/// <summary>What the person agreed to is not what would happen. Says nothing of the new receiver: the page reads it, shows it, and asks again.</summary>
public sealed class PackageAdviceProviderChangedException() : InvalidOperationException("The AI model was changed since this page was opened, so nothing was sent. Reload the page to see where the files would go now.");

public sealed class PackageAdviceLimitReachedException(string message) : InvalidOperationException(message)
{
    public static PackageAdviceLimitReachedException OfThePerson(int limit) => new($"You asked {limit} times in this space within an hour. Try again later.");

    public static PackageAdviceLimitReachedException OfTheSpace(int limit) => new($"This space asked {limit} times within an hour. Try again later.");

    public static PackageAdviceLimitReachedException Open(int limit) => new($"{limit} packages of this space are being looked at now. Try again when one is done.");

    /// <summary>Says nothing of who else asks.</summary>
    public static PackageAdviceLimitReachedException OpenEverywhere(int limit) => new($"Squid is already looking at {limit} packages. Try again soon.");
}
