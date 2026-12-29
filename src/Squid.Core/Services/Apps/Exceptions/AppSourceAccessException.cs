using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>A repository could not be read for want of an access token that works. The words are for the person and name neither the token nor the host's answer.</summary>
public sealed class AppSourceAccessException : InvalidOperationException
{
    private AppSourceAccessException(string code, string message) : base(message) => Code = code;

    /// <summary>One of <see cref="AppSetupResultCodes"/>.</summary>
    public string Code { get; }

    public static AppSourceAccessException NeedsToken() => new(AppSetupResultCodes.SourceNeedsToken, "Squid cannot read this repository: it does not exist, or it is private. Check the address, or give an access token that may read it.");

    public static AppSourceAccessException Refused() => new(AppSetupResultCodes.SourceTokenRefused, "The repository host did not accept the access token for this repository. The token may have expired or been withdrawn, or it may not read this repository. Give another one, or check the address.");

    public static AppSourceAccessException Unreadable() => new(AppSetupResultCodes.SourceTokenRefused, "Squid can no longer read the access token it kept for this repository. Give it again.");
}
