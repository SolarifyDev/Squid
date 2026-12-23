using Squid.Core.Settings.Authentication;

namespace Squid.Core.Services.Authentication.TwoFactor;

/// <summary>
/// Validates <c>Authentication:TwoFactor:*</c> configuration eagerly at container startup so invalid
/// issuer names, out-of-range bounds, or malformed <c>TrustedProxies</c> entries fail fast at boot
/// rather than surfacing on the first MFA request.
/// </summary>
public sealed class TwoFactorAuthenticationStartupCheck(TwoFactorAuthenticationSetting setting) : IStartable
{
    public void Start() => setting.Validate();
}
