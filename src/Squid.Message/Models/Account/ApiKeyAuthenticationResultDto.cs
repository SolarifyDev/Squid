using Squid.Message.Enums.Account;

namespace Squid.Message.Models.Account;

/// <summary>The outcome of authenticating a presented API key; <see cref="Identity"/> is set only when the outcome is <see cref="ApiKeyAuthenticationOutcome.Authenticated"/>.</summary>
public class ApiKeyAuthenticationResultDto
{
    public ApiKeyAuthenticationOutcome Outcome { get; set; }

    public ApiKeyIdentityDto Identity { get; set; }
}
