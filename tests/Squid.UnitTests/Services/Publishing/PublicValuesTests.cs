using System.Linq;
using Squid.Core.Services.Publishing.Inspectors.Variables;

namespace Squid.UnitTests.Services.Publishing;

public class PublicValuesTests
{
    // The tokens are made up for this test: a header, one claim, and "sig".
    [Theory]
    [InlineData("VITE_API_URL=https://api.example.com", false)]
    [InlineData("VITE_SUPABASE_ANON_KEY=eyJhbGciOiJIUzI1NiJ9.eyJyb2xlIjogImFub24ifQ.c2ln", false)]
    [InlineData("VITE_SUPABASE_KEY=\"eyJhbGciOiJIUzI1NiJ9.eyJyb2xlIjogInNlcnZpY2Vfcm9sZSJ9.c2ln\"", true)]
    [InlineData("VITE_SUPABASE_ANON_KEY=eyJhbGciOiJIUzI1NiJ9.eyJyb2xlIjogInNlcnZpY2Vfcm9sZSJ9.c2ln", true)]
    [InlineData("VITE_SESSION=eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiAiMSJ9.c2ln", true)]
    [InlineData("VITE_SESSION=eyJx.%%%.c2ln", true)]
    [InlineData("VITE_STRIPE_KEY=pk_live_abc123def456", true)]
    [InlineData("VITE_STRIPE_PUBLISHABLE_KEY=pk_live_abc123def456", false)]
    [InlineData("VITE_STRIPE_PUBLISHABLE_KEY=sk_live_abc123def456", true)]
    [InlineData("VITE_FIREBASE_API_KEY=AIzaSyAbcdefghijk", false)]
    [InlineData("VITE_FIREBASE_PRIVATE_KEY=AIzaSyAbcdefghijk", true)]
    [InlineData("VITE_FIREBASE_ADMIN_KEY=AIzaSyAbcdefghijk", true)]
    [InlineData("VITE_FIREBASE_SERVICE_ACCOUNT_KEY=q83vEjRWeJA", true)]
    [InlineData("VITE_FIREBASE_SERVICEACCOUNT_KEY=q83vEjRWeJA", true)]
    [InlineData("VITE_MAPS_SERVER_KEY=AIzaSyAbcdefghijk", true)]
    [InlineData("VITE_FIREBASE_KEY=eyJ0eXBlIjoic2VydmljZV9hY2NvdW50In0=", true)]
    [InlineData("VITE_FIREBASE_KEY=ewogICJ0eXBlIjogInNlcnZpY2VfYWNjb3VudCIKfQ==", true)]
    [InlineData("VITE_MAPBOX_SECRET_TOKEN=q83vEjRWeJA", true)]
    [InlineData("VITE_MAPBOX_TOKEN=sk.eyJ1Ijoic2hvcCJ9.c2ln", true)]
    [InlineData("VITE_MAPBOX_TOKEN=pk.eyJ1Ijoic2hvcCJ9.c2ln", false)]
    [InlineData("VITE_GOOGLE_MAPS_API_KEY=AIzaSyAbcdefghijk", false)]
    [InlineData("VITE_GEMINI_API_KEY=AIzaSyAbcdefghijk", true)]
    [InlineData("VITE_OPENAI=sk-proj-abcdefghijk", true)]
    [InlineData("NEXT_PUBLIC_DB=postgres://shop:pw@db/shop", true)]
    [InlineData("NEXT_PUBLIC_PEM=\"-----BEGIN PRIVATE KEY-----", true)]
    [InlineData("VITE_ADMIN_PASSWORD=hunter2", true)]
    [InlineData("VITE_PASSWORD_LOGIN=true", false)]
    [InlineData("VITE_TOKEN=", false)]
    [InlineData("VITE_API_KEY=your-api-key", false)]
    [InlineData("VITE_TITLE=\"My shop\"", false)]
    public void AValueThatDoesNotBelongInABrowser_IsTold(string line, bool looksPrivate)
    {
        PublicValues.Read(".env", line).Single().LooksPrivate.ShouldBe(looksPrivate);
    }

    [Fact]
    public void EachLine_IsFoundWithItsPlace_AndOnlyPublicOnes()
    {
        var found = PublicValues.Read(".env.production", "DATABASE_URL=postgres://a:b@db/x\r\n# VITE_OLD=1\nexport VITE_A = 1\nVITE_=2\nSECRET=x\rPUBLIC_B=2\nVITE_A=3");

        found.Select(v => $"{v.File}:{v.Line} {v.Name}={v.Value}").ShouldBe([".env.production:3 VITE_A=1", ".env.production:6 PUBLIC_B=2", ".env.production:7 VITE_A=3"]);
    }
}
