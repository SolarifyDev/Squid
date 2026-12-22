namespace Squid.Core.Persistence.Entities.Account;

public class UserAccount : IEntity<int>, IAuditable
{
    public int Id { get; set; }

    public string UserName { get; set; }

    public string NormalizedUserName { get; set; }

    public string DisplayName { get; set; }

    public string PasswordHash { get; set; }

    public bool IsDisabled { get; set; }

    public bool IsSystem { get; set; }

    public bool MustChangePassword { get; set; }

    /// <summary>A service account: login always refuses it, it has no usable password and acts only through API keys.</summary>
    public bool IsService { get; set; }

    /// <summary>The version a web sign-in must carry to be accepted. Goes up by one whenever the sign-ins made so far must end: the password is changed or reset, the account is disabled, or MFA is enrolled/reset/recovered.</summary>
    public int SignInVersion { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
