using Squid.Message.Constants;

namespace Squid.Core.Persistence.Entities.Account;

public class UserAccountMfa : IEntity
{
    public int UserAccountId { get; set; }

    public string FactorType { get; set; } = MfaFactorTypes.Totp;

    public string SecretCiphertext { get; set; }

    public string PendingSecretCiphertext { get; set; }

    public string PendingEnrollmentScope { get; set; }

    public DateTimeOffset? EnabledAt { get; set; }

    public long? LastAcceptedTimestep { get; set; }

    public bool ReenrollmentRequired { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
