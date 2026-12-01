namespace Squid.Message.Enums.Account;

/// <summary>Filters keys by expiry. A key without an expiry date is always active and never expiring.</summary>
public enum ApiKeyState
{
    /// <summary>Not expired.</summary>
    Active = 1,

    /// <summary>Past its expiry date.</summary>
    Expired = 2,

    /// <summary>Not expired yet, but expiring within the request's <c>ExpiringWithinDays</c>.</summary>
    Expiring = 3
}
