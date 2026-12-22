namespace Squid.Core.Services.Secrets.Exceptions;

/// <summary>
/// An AI agent's call would make a value only a person may see (a new API key), but the account its key belongs to cannot sign in to Squid (a
/// service account, a disabled or system account), so nobody could ever view it. Nothing is made.
/// </summary>
public sealed class RevealNeedsAPersonException(string messageName) : InvalidOperationException($"{messageName} makes a value only a person may see, but the account this AI agent's key belongs to cannot sign in to Squid to view it; nothing was made")
{
    public const string ErrorKind = "RevealNeedsAPerson";

    public string MessageName { get; } = messageName;
}
