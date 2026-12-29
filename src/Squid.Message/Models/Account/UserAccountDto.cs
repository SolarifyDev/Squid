namespace Squid.Message.Models.Account;

public class UserAccountDto : IBaseModel
{
    public int Id { get; set; }

    public string UserName { get; set; }

    public string DisplayName { get; set; }

    public bool IsSystem { get; set; }

    public bool IsDisabled { get; set; }

    /// <summary>A service account: it never logs in and is used through API keys only.</summary>
    public bool IsService { get; set; }

    /// <summary>Whether the user currently has an active two-factor authentication factor enrolled.</summary>
    public bool TwoFactorEnabled { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
}
