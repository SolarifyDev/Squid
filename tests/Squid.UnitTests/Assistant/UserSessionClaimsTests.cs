using System.Linq;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Message.Constants;

namespace Squid.UnitTests.Assistant;

/// <summary>An identity built for the assistant reads like the one a login produces: the same claims, from the one place that names them.</summary>
public class UserSessionClaimsTests
{
    private const string TestKey = "assistant-claims-test-key";

    private static readonly UserAccount User = new() { Id = 41, UserName = "alice", DisplayName = "Alice A", IsSystem = false, SignInVersion = 3 };

    [Fact]
    public void TheClaims_AreExactlyWhatALoginTokenCarries_ButItsOwnId()
    {
        var token = new UserTokenService(Configuration()).GenerateToken(User).AccessToken;
        var validated = new JwtSecurityTokenHandler().ValidateToken(token, Validation(), out _);

        var fromToken = validated.Claims.Where(c => c.Type != JwtRegisteredClaimNames.Jti).Select(c => (c.Type, c.Value)).Where(c => Of().Any(o => o.Type == c.Type)).ToList();

        fromToken.ShouldBe(Of().Select(c => (c.Type, c.Value)).ToList(), ignoreOrder: true);
    }

    [Fact]
    public void TheClaims_NameTheUser()
    {
        var claims = UserSessionClaims.Of(User);

        claims.Single(c => c.Type == ClaimTypes.NameIdentifier).Value.ShouldBe("41");
        claims.Single(c => c.Type == ClaimTypes.Name).Value.ShouldBe("alice");
        claims.Single(c => c.Type == "display_name").Value.ShouldBe("Alice A");
        claims.Single(c => c.Type == "is_system").Value.ShouldBe("false");
        claims.Single(c => c.Type == SquidClaimTypes.SignInVersion).Value.ShouldBe("3");
    }

    /// <summary>Every sign-in handed out names the claim: renamed, each of them reads as version 0 and everyone whose password ever changed is signed out.</summary>
    [Fact]
    public void TheVersionsClaimName_IsPinned() => SquidClaimTypes.SignInVersion.ShouldBe("squid:sign_in_version");

    private static List<Claim> Of() => UserSessionClaims.Of(User);

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = TestKey }).Build();

    private static TokenValidationParameters Validation() => new() { ValidateIssuer = false, ValidateAudience = false, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestKey.PadRight(256 / 8, '\0'))) };
}
