using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.Core.Services.Authentication;

public interface IUserTokenService : IScopedDependency
{
    (string AccessToken, DateTime ExpiresAtUtc) GenerateToken(UserAccount userAccount);

    (string AccessToken, DateTime ExpiresAtUtc) GenerateMfaToken(UserAccount userAccount, VerifiedMfaSession verifiedMfa);
}

public class UserTokenService : IUserTokenService
{
    private readonly byte[] _keyBytes;
    private readonly double _expiryHours;
    private readonly TimeProvider _timeProvider;

    public UserTokenService(IConfiguration configuration)
        : this(configuration, TimeProvider.System)
    {
    }

    internal UserTokenService(IConfiguration configuration, TimeProvider timeProvider)
    {
        var key = new JwtSymmetricKeySetting(configuration).Value;

        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Authentication:Jwt:SymmetricKey is not configured");

        _keyBytes = Encoding.UTF8.GetBytes(key.PadRight(256 / 8, '\0'));
        _expiryHours = configuration.GetValue<double?>("Authentication:Jwt:UserTokenExpiryHours") ?? 24;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public (string AccessToken, DateTime ExpiresAtUtc) GenerateToken(UserAccount userAccount)
    {
        ArgumentNullException.ThrowIfNull(userAccount);

        var nowUtc = _timeProvider.GetUtcNow();
        var claims = UserSessionClaims.Of(userAccount);

        claims.Add(new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")));
        claims.Add(new Claim(SquidClaimTypes.AuthMethod, AuthMethodValues.Password));
        claims.Add(new Claim(SquidClaimTypes.AuthTime, nowUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));

        return CreateSignedToken(claims, nowUtc);
    }

    public (string AccessToken, DateTime ExpiresAtUtc) GenerateMfaToken(UserAccount userAccount, VerifiedMfaSession verifiedMfa)
    {
        ArgumentNullException.ThrowIfNull(userAccount);
        ArgumentNullException.ThrowIfNull(verifiedMfa);

        if (string.IsNullOrWhiteSpace(verifiedMfa.FactorType))
            throw new ArgumentException("Verified MFA factor type is required.", nameof(verifiedMfa));

        var factorType = verifiedMfa.FactorType.Trim();
        var nowUtc = _timeProvider.GetUtcNow();
        var claims = UserSessionClaims.Of(userAccount);

        claims.Add(new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")));
        claims.Add(new Claim(SquidClaimTypes.AuthMethod, AuthMethodValues.Password));
        claims.Add(new Claim(SquidClaimTypes.AuthMethod, AuthMethodValues.Mfa));
        claims.Add(new Claim(SquidClaimTypes.AuthMethod, factorType));
        claims.Add(new Claim(SquidClaimTypes.MfaFactor, factorType));
        claims.Add(new Claim(SquidClaimTypes.MfaPolicyVersion, verifiedMfa.PolicyVersion.ToString(CultureInfo.InvariantCulture)));
        claims.Add(new Claim(SquidClaimTypes.AuthTime, verifiedMfa.AuthenticatedAtUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64));

        return CreateSignedToken(claims, nowUtc);
    }

    private (string AccessToken, DateTime ExpiresAtUtc) CreateSignedToken(List<Claim> claims, DateTimeOffset nowUtc)
    {
        var securityKey = new SymmetricSecurityKey(_keyBytes);
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);
        var expiresAtUtc = nowUtc.UtcDateTime.AddHours(_expiryHours <= 0 ? 24 : _expiryHours);

        var token = new JwtSecurityToken(
            issuer: "squid",
            audience: "squid-api",
            claims: claims,
            expires: expiresAtUtc,
            signingCredentials: credentials);

        return (new JwtSecurityTokenHandler().WriteToken(token), expiresAtUtc);
    }
}
