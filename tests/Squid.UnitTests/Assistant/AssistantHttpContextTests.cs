using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Api.Assistant;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Assistant;

/// <summary>The synthetic request, read by the real accessors the pipeline uses: a person's identity, an assistant origin, never an interactive session, and never the internal user.</summary>
public class AssistantHttpContextTests
{
    private static HttpContext Context(int spaceId = 4)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "12"), new Claim(ClaimTypes.Name, "alice")], AuthenticationSchemeConstants.AssistantAuthenticationType));

        return AssistantHttpContext.Create(principal, Mock.Of<IServiceProvider>(), spaceId);
    }

    [Fact]
    public void TheOrigin_IsAssistant_AndTheCallIsAnAiAgentCall_NotAnInteractiveSession()
    {
        var context = Context();

        HttpCallerOriginAccessor.Resolve(context).ShouldBe(CallerOrigin.Assistant);
        HttpCallerOriginAccessor.IsInteractive(context).ShouldBeFalse();
        new HttpRequestProvenanceAccessor(new HttpContextAccessor { HttpContext = context }).Current.Origin.ShouldBe(CallerOrigin.Assistant);
    }

    [Fact]
    public void TheCurrentUser_IsTheUser_ReadFromTheClaims()
    {
        var user = new ApiUser(new HttpContextAccessor { HttpContext = Context() });

        user.Id.ShouldBe(12);
        user.Name.ShouldBe("alice");
        user.IsInternal.ShouldBeFalse();
    }

    [Fact]
    public void TheSpaceHeader_IsTheCallsSpace_SoMembershipIsChecked()
    {
        Context(4).Request.Headers[Squid.Core.Middlewares.SpaceScope.SpaceScopeHeaders.SpaceId].ToString().ShouldBe("4");
    }
}
