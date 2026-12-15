using Microsoft.AspNetCore.Http;
using Squid.Core.Services.AiAgents;

namespace Squid.UnitTests.Services.Assistant.Writes;

/// <summary>The run an assistant call is made for is a feature of its synthetic request, and nothing else says it.</summary>
public class AssistantRunAccessorTests
{
    [Fact]
    public void TheRun_IsReadFromTheAmbientRequest()
    {
        var run = Guid.NewGuid();
        var context = new DefaultHttpContext();
        context.Features.Set<IAssistantRunFeature>(new AssistantRunFeature(run));

        new HttpAssistantRunAccessor(new HttpContextAccessor { HttpContext = context }).Current.ShouldBe(run);
    }

    [Fact]
    public void ARequestWithoutOne_AndNoRequestAtAll_HaveNoRun()
    {
        new HttpAssistantRunAccessor(new HttpContextAccessor { HttpContext = new DefaultHttpContext() }).Current.ShouldBeNull();
        new HttpAssistantRunAccessor(new HttpContextAccessor()).Current.ShouldBeNull();
    }
}
