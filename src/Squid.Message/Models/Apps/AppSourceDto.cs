namespace Squid.Message.Models.Apps;

/// <summary>The repository an app is published from. Publishing <see cref="Address"/> again publishes what it holds then.</summary>
public class AppSourceDto
{
    /// <summary>The address as it was given, without a name or password; null when nothing was fetched from it yet.</summary>
    public string Address { get; set; }

    /// <summary>Squid keeps an access token for this repository. The token itself is never shown.</summary>
    public bool HasAccessToken { get; set; }

    /// <summary>The name of whoever gave the token, also once their account is disabled; null without one. Everybody who may publish the app publishes with it.</summary>
    public string AccessTokenGivenBy { get; set; }

    /// <summary>When the token was given; null without one.</summary>
    public DateTimeOffset? AccessTokenDate { get; set; }

    /// <summary>Since when the host refuses the token; null while it works. It is tried again with the next publish.</summary>
    public DateTimeOffset? AccessTokenRefusedDate { get; set; }
}
