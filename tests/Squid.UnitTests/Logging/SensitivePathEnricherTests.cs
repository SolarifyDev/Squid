using Squid.Api.Logging;

namespace Squid.UnitTests.Logging;

public class SensitivePathEnricherTests
{
    [Theory]
    [InlineData("POST /api/v2/package-uploads/squ1.a.b responded 200", "POST /api/v2/package-uploads/*** responded 200")]
    [InlineData("GET /uploads/squ1.a.b responded 200", "GET /uploads/*** responded 200")]
    [InlineData("https://squid.example/uploads/squ1.a.b?x=1", "https://squid.example/uploads/***?x=1")]
    [InlineData("GET /api/v2/packages/Acme.Web/versions", "GET /api/v2/packages/Acme.Web/versions")]
    public void TheTicket_InAnUploadUrlOrAnUploadPageLink_IsMasked_AndNothingElse(string text, string expected)
    {
        SensitivePathEnricher.Masked(text).ShouldBe(expected);
    }
}
