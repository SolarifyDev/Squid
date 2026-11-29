namespace Squid.Message.Enums.Account;

/// <summary>
/// What a presented API key resolved to. Unknown, disabled and disabled-owner keys deliberately share <see cref="Rejected"/>,
/// so a caller cannot learn which keys or owners exist; only the holder of a real key can see that it has <see cref="Expired"/>.
/// </summary>
public enum ApiKeyAuthenticationOutcome
{
    Authenticated,

    Expired,

    Rejected
}
