using System.Linq;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using Squid.UnitTests.Services.Packages.BuiltIn;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The variables an example environment file names, over real archives: who can give each a value, what is kept of the example's value, and that a real one is never read.</summary>
public class VariablesInspectorTests
{
    private const string RealSecret = "do-not-keep-4711";

    // === who can give it a value ===

    [Theory]
    [InlineData("PORT=3000", PackageVariableKind.Platform, false, false)]
    [InlineData("NODE_ENV=development", PackageVariableKind.Platform, false, false)]
    [InlineData("HOSTNAME=localhost", PackageVariableKind.Platform, false, false)]
    [InlineData("HOST=0.0.0.0", PackageVariableKind.Person, false, false)]
    [InlineData("NEXT_PUBLIC_PORT=3000", PackageVariableKind.Person, false, false)]
    [InlineData("NEXTAUTH_URL=http://localhost:3000", PackageVariableKind.Person, false, false)]
    [InlineData("SESSION_SECRET=", PackageVariableKind.RandomSecret, true, false)]
    [InlineData("JWT_SECRET=changeme", PackageVariableKind.RandomSecret, true, false)]
    [InlineData("SECRET_KEY=abc", PackageVariableKind.RandomSecret, true, false)]
    [InlineData("DATABASE_URL=postgres://user:pass@localhost:5432/app", PackageVariableKind.Service, true, true)]
    [InlineData("POSTGRES_USER=app", PackageVariableKind.Service, false, true)]
    [InlineData("DB_PASSWORD=x", PackageVariableKind.Service, true, true)]
    [InlineData("REDIS_URL=", PackageVariableKind.Service, true, true)]
    [InlineData("REDIS_REST_TOKEN=abc", PackageVariableKind.Service, true, true)]
    [InlineData("DB_ENCRYPTION_KEY=abc", PackageVariableKind.Service, true, true)]
    [InlineData("SHOP_PRIVATE_DATABASE_URL=", PackageVariableKind.Service, true, true)]
    [InlineData("UPSTASH_REDIS_REST_URL=", PackageVariableKind.Person, false, true)]
    [InlineData("LOG_LEVEL=info", PackageVariableKind.Default, false, false)]
    [InlineData("MAX_TOKENS=1000", PackageVariableKind.Default, false, false)]
    [InlineData("TOKEN_TTL=3600", PackageVariableKind.Default, false, false)]
    [InlineData("PASSWORD_MIN_LENGTH=8", PackageVariableKind.Default, false, false)]
    [InlineData("PASSWORD_LOGIN=true", PackageVariableKind.Default, false, false)]
    [InlineData("TokenLifetime=7d", PackageVariableKind.Default, false, false)]
    [InlineData("TOKEN_TTL=", PackageVariableKind.Person, false, true)]
    [InlineData("AUTH_DOMAIN=shop.io", PackageVariableKind.Default, false, false)]
    [InlineData("ConnectionStrings__Default=", PackageVariableKind.Service, true, true)]
    [InlineData("Google__ClientSecret=", PackageVariableKind.Person, true, true)]
    [InlineData("smtppassword=", PackageVariableKind.Person, true, true)]
    [InlineData("DBPASS=", PackageVariableKind.Person, true, true)]
    [InlineData("HTTP_AUTH=", PackageVariableKind.Person, true, true)]
    [InlineData("GREETING=\"Hello there\"", PackageVariableKind.Person, true, true)]
    [InlineData("STRIPE_SECRET_KEY=sk_test_xxx", PackageVariableKind.Person, true, true)]
    [InlineData("CLERK_JWT_SECRET=", PackageVariableKind.Person, true, true)]
    [InlineData("STRIPE_WEBHOOK_SECRET_APPS=abc", PackageVariableKind.Person, true, true)]
    [InlineData("GCLOUD_CREDENTIALS_CONTENTS=abc", PackageVariableKind.Person, true, true)]
    [InlineData("SIGNING_PRIVATE_KEY_PEM=abc", PackageVariableKind.Person, true, true)]
    [InlineData("OPENAI_API_KEY=", PackageVariableKind.Person, true, true)]
    [InlineData("LICENSE=ABCDE-FGHIJ-KLMNO", PackageVariableKind.Person, true, true)]
    [InlineData("SHOP_LICENCE=ABCDE-FGHIJ-KLMNO", PackageVariableKind.Person, true, true)]
    [InlineData("SERIAL=ABCDE-FGHIJ-KLMNO", PackageVariableKind.Person, true, true)]
    [InlineData("ACCEPT_LICENSE=true", PackageVariableKind.Default, false, false)]
    [InlineData("SUPPORT_EMAIL=", PackageVariableKind.Person, false, true)]
    public async Task Variable_IsSortedByWhoCanGiveIt(string line, PackageVariableKind kind, bool secret, bool needsPerson)
    {
        var variable = await OnlyAsync(line);

        variable.Kind.ShouldBe(kind);
        variable.Secret.ShouldBe(secret);
        variable.NeedsPerson.ShouldBe(needsPerson);
    }

    [Theory]
    [InlineData("VITE_SUPABASE_ANON_KEY=your-anon-key-here", "a key meant for the browser", false)]
    [InlineData("NEXT_PUBLIC_STRIPE_PUBLISHABLE_KEY=", "a key meant for the browser", false)]
    [InlineData("VITE_OPENAI_API_KEY=", "a secret that would end up in the browser", true)]
    [InlineData("REACT_APP_TITLE=Shop", "a plain value", false)]
    public async Task BuildTimeVariable_IsMarked_AndStillSaysWhetherItIsASecret(string line, string why, bool secret)
    {
        var variable = await OnlyAsync(line);

        variable.BuildTime.ShouldBeTrue();
        variable.Secret.ShouldBe(secret, why);
    }

    [Fact]
    public async Task ServerSideVariable_IsNotBuildTime() => (await OnlyAsync("LOG_LEVEL=info")).BuildTime.ShouldBeFalse();

    [Theory]
    [InlineData("Dockerfile", "PORT=3000", PackageVariableKind.Platform)]
    [InlineData("api/Dockerfile", "PORT=3000", PackageVariableKind.Platform)]
    [InlineData("Dockerfile", "NODE_ENV=development", PackageVariableKind.Person)]
    [InlineData("api/Dockerfile", "NODE_ENV=development", PackageVariableKind.Person)]
    [InlineData("Dockerfile", "HOSTNAME=localhost", PackageVariableKind.Person)]
    public async Task WithADockerfileOfItsOwn_SquidGivesOnlyThePort(string dockerfile, string line, PackageVariableKind kind)
    {
        var variable = (await Inspect.ZipAsync((dockerfile, "FROM x"), (".env.example", line), ("readme.md", ""))).Variables.Single();

        variable.Kind.ShouldBe(kind);
        variable.Value.ShouldBeNull("the example's value is of the developer's own machine");
        variable.NeedsPerson.ShouldBeFalse("the app starts without it");
    }

    // === what is kept of the example's value ===

    [Theory]
    [InlineData("LOG_LEVEL=info", "info")]
    [InlineData("export LOG_LEVEL=info", "info")]
    [InlineData("  LOG_LEVEL = info  ", "info")]
    [InlineData("LOG_LEVEL=info # how much to say", "info")]
    [InlineData("APP_TITLE=\"Shop\" # 1", "Shop")]
    [InlineData("APP_TITLE='Shop'\r", "Shop")]
    [InlineData("COLOR=#ff0000", null)]
    [InlineData("PORT=3000", null)]
    [InlineData("NODE_ENV=development", null)]
    [InlineData("HOST=0.0.0.0", null)]
    [InlineData("APP_TITLE=", null)]
    [InlineData("APP_TITLE=your-title-here", null)]
    [InlineData("APP_TITLE=yourtown", "yourtown")]
    [InlineData("API_HOST=<your host>", null)]
    [InlineData("REGION=changeme", null)]
    [InlineData("REGION=xxxxxxxx", null)]
    [InlineData("API_HOST=https://api.example.com", null)]
    [InlineData("API_HOST=https://${DOMAIN}/api", null)]
    [InlineData("API_HOST=#{Octopus.Machine}", null)]
    [InlineData("API_HOST=$(curl evil)", null)]
    [InlineData("DEBUG=false", "false")]
    [InlineData("TIMEOUT=1.5s", "1.5s")]
    [InlineData("REGION=us-east-1", "us-east-1")]
    [InlineData("UPLOADS=./data/uploads", "./data/uploads")]
    [InlineData("COOKIE_PATH=/", "/")]
    [InlineData("API_HOST=https://api2.shop.io:8443/api/v1/", "https://api2.shop.io:8443/api/v1/")]
    [InlineData("API_HOST=10.0.0.7:5432", "10.0.0.7:5432")]
    public async Task DefaultValue_IsKeptOnlyWhenItCanBeUsedAsItStands(string line, string expected) => (await OnlyAsync(line)).Value.ShouldBe(expected);

    [Theory]
    [InlineData("STRIPE_SECRET_KEY=" + RealSecret)]
    [InlineData("SESSION_SECRET=" + RealSecret)]
    [InlineData("DATABASE_URL=postgres://u:" + RealSecret + "@db/app")]
    [InlineData("BACKEND=https://admin:" + RealSecret + "@api.internal/v1")]
    [InlineData("SOMETHING=ghp_" + RealSecret)]
    [InlineData("SOMETHING=eyJhbGciOiJIUzI1NiJ9." + RealSecret)]
    [InlineData("SOMETHING=0123456789abcdef0123456789abcdef" + "4711")]
    [InlineData("ConnectionStrings__Default=Server=db;Database=app;User Id=sa;Password=hunter4711")]
    [InlineData("DB_DSN_TEXT=host=db user=app password=hunter4711")]
    [InlineData("Authentication__Google__ClientSecret=abc-4711")]
    [InlineData("dbPassword=hunter4711")]
    [InlineData("authToken=abc-4711")]
    [InlineData("SMTPPASSWORD=hunter4711")]
    [InlineData("DISCORD_WEBHOOK=https://discord.com/api/webhooks/4711/abc-DEF")]
    [InlineData("SLACK_HOOK=https://hooks.slack.com/services/T0/B0/abcDEF4711")]
    [InlineData("NOTIFY=https://hooks.slack.com/services/T0/B0/abcDEF4711")]
    [InlineData("NOTIFY=https://eo1a2b4711c.m.pipedream.net")]
    [InlineData("API_ENDPOINT=https://api.shop.io/v1?api_key=abc4711")]
    [InlineData("ADMIN_PIN=4711")]
    [InlineData("PASSWORD_SALT=abc-4711")]
    [InlineData("ADMIN_PASSWORD_HASH=5f4711cc3b")]
    [InlineData("HTTP_AUTH=admin:hunter4711")]
    [InlineData("SOMETHING=admin:hunter4711")]
    [InlineData("SOMETHING=admin:4711")]
    [InlineData("SOMETHING=pa$sword4711")]
    [InlineData("SOMETHING=hunter4711")]
    [InlineData("SOMETHING=correct horse battery 4711")]
    [InlineData("SOMETHING=host=db.example.com password=hunter4711")]
    [InlineData("TOKEN_TTL=abc4711")]
    [InlineData("SIGNING_KEY=\"-----BEGIN PRIVATE KEY-----\nQUJD" + "4711==\n-----END PRIVATE KEY-----\"\nLOG_LEVEL=info")]
    [InlineData("SIGNING_KEY=-----BEGIN PRIVATE KEY-----\nQUJD" + "4711==\n-----END PRIVATE KEY-----\nLOG_LEVEL=info")]
    public async Task ARealSecretInAnExample_IsMarkedSecret_AndNothingOfItIsKept(string text)
    {
        var facts = await ExampleAsync(text);

        facts.Variables[0].Secret.ShouldBeTrue();
        facts.Variables[0].Value.ShouldBeNull();
        PackageFactsJson.Serialize(facts).ShouldNotContain("4711");
    }

    [Fact]
    public async Task AValueOverSeveralLines_DoesNotHideWhatFollows()
    {
        var facts = await ExampleAsync("SIGNING_KEY=\"-----BEGIN\nA=b\n-----END\"\nLOG_LEVEL=info");

        facts.Variables.Select(v => (v.Name, v.Source.Line)).ShouldBe([("SIGNING_KEY", 1), ("LOG_LEVEL", 4)]);
    }

    [Fact]
    public async Task AStrayQuote_DoesNotSwallowTheRestOfTheFile() => (await ExampleAsync("TITLE=\"Shop\nLOG_LEVEL=info")).Variables.Select(v => v.Name).ShouldBe(["TITLE", "LOG_LEVEL"]);

    [Theory]
    [InlineData("TITLE=\"Shop\nLOG_LEVEL=info\nREGION=eu\nNAME=\"x\"", 3)]
    [InlineData("KEY=-----BEGIN\nLOG_LEVEL=info", 1)]
    [InlineData("TITLE=\"Shop\nLOG_LEVEL=info", null)]
    [InlineData("KEY=\"-----BEGIN\nQUJD==\n-----END\"\nLOG_LEVEL=info", null)]
    public async Task LinesTakenIntoAValue_AreSaid_UnlessTheyAreAKeyBlock(string text, int? lines)
    {
        var skipped = (await ExampleAsync(text)).Findings?.Single();

        skipped?.Key.ShouldBe(PackageFindingKeys.VariableLinesSkipped);
        skipped?.Source.Line.ShouldBe(1);
        skipped?.Value.ShouldBe(lines?.ToString());
        (skipped == null).ShouldBe(lines == null);
    }

    [Theory]
    [InlineData("SOMETHING=hunter2")]
    [InlineData("SOMETHING=abc-123")]
    [InlineData("SOMETHING=abcdefghijklmnop")]
    [InlineData("SOMETHING=aBcDef")]
    [InlineData("SOMETHING=1234567890")]
    [InlineData("SOMETHING=/run/aB3dE")]
    public async Task AValueThatMayBeAPassword_IsASecret(string line) => (await OnlyAsync(line)).ShouldSatisfyAllConditions(v => v.Secret.ShouldBeTrue(), v => v.Value.ShouldBeNull());

    // === localhost ===

    [Theory]
    [InlineData("API_HOST=http://localhost:4000", true)]
    [InlineData("API_HOST=127.0.0.1", true)]
    [InlineData("API_HOST=[::1]:4000", true)]
    [InlineData("API_HOST=https://localhost.shop.io", false)]
    [InlineData("API_HOST=https://api.shop.io", false)]
    public async Task AValueThatNamesLocalhost_IsFlagged_AndNeedsAPerson(string line, bool flagged)
    {
        var variable = await OnlyAsync(line);

        variable.NamesLocalhost.ShouldBe(flagged);
        variable.NeedsPerson.ShouldBe(flagged);
    }

    // === source and confidence ===

    [Fact]
    public async Task Variables_SayWhereTheyWereRead_RelativeToTheEffectiveRoot()
    {
        var facts = await Inspect.TarGzAsync(("shop/.env.example", "# settings\n\nLOG_LEVEL=info\n"), ("shop/app.js", "1"));

        facts.Variables.Single().Source.File.ShouldBe(".env.example");
        facts.Variables.Single().Source.Line.ShouldBe(3);
    }

    [Theory]
    [InlineData("OPENAI_API_KEY=your-key-here", FindingConfidence.High)]
    [InlineData("OPENAI_API_KEY=", FindingConfidence.Medium)]
    [InlineData("LOG_LEVEL=info", FindingConfidence.High)]
    [InlineData("APP_URL=", FindingConfidence.Medium)]
    public async Task Confidence_IsLowerWhenTheExampleSaysLess(string line, FindingConfidence expected) => (await OnlyAsync(line)).Confidence.ShouldBe(expected);

    [Fact]
    public async Task ANameTwiceInAFile_TakesTheLast_AndInTwoFilesTheFirstFile()
    {
        var facts = await Inspect.ZipAsync((".env.example", "LOG_LEVEL=info\nLOG_LEVEL=warn"), (".env.sample", "LOG_LEVEL=debug\nREGION=eu"));

        facts.Variables.Select(v => (v.Name, v.Value, v.Source.File)).ShouldBe([("LOG_LEVEL", "warn", ".env.example"), ("REGION", "eu", ".env.sample")]);
    }

    // === a real environment file ===

    [Fact]
    public async Task ARealEnvironmentFile_IsReportedByItsPath_AndNeverRead()
    {
        var reads = new VariablesInspector().FilesToRead;
        var facts = await Inspect.ZipAsync((".env", "API_KEY=" + RealSecret), (".env.production", "OTHER=" + RealSecret), ("app.js", "1"));

        VariablesInspector.RealFiles.Intersect(reads).ShouldBeEmpty();
        facts.Findings.Select(f => (f.Key, f.Value, f.NeedsPerson)).ShouldBe([(PackageFindingKeys.EnvironmentFile, ".env", true), (PackageFindingKeys.EnvironmentFile, ".env.production", true)]);
        facts.Variables.ShouldBeNull();
        PackageFactsJson.Serialize(facts).ShouldNotContain("API_KEY");
        PackageFactsJson.Serialize(facts).ShouldNotContain(RealSecret);
    }

    // === bounds ===

    [Fact]
    public async Task MoreVariablesThanAreKept_IsSaid()
    {
        var facts = await ExampleAsync(string.Join('\n', Enumerable.Range(0, 5000).Select(i => $"NAME_{i}=v")));

        facts.Variables.Count.ShouldBe(VariablesInspector.MaxVariables);
        facts.Findings.Single().Key.ShouldBe(PackageFindingKeys.VariablesTruncated);
    }

    [Fact]
    public async Task VariablesAtTheirLongest_StayWithinTheStoredCap()
    {
        var facts = await ExampleAsync(string.Join('\n', Enumerable.Range(0, 100).Select(i => $"{new string('N', 120)}_{i}=https://{string.Join('.', Enumerable.Repeat(string.Join('-', Enumerable.Repeat("abcdefghijklmnopqrst", 4)), 5))}")));

        PackageFactsJson.Serialize(facts).Length.ShouldBeLessThanOrEqualTo(PackageInspectionService.MaxFactsJsonLength);
        facts.Is(PackageFactKeys.FactsTruncated).ShouldBeTrue();
        facts.Variables.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("://")]
    [InlineData("a:")]
    [InlineData("your")]
    [InlineData("127.")]
    [InlineData("a1")]
    public async Task AHugeValue_IsNotKept_AndCostsNoFindings(string repeated)
    {
        var facts = await ExampleAsync("BLOB=" + string.Concat(Enumerable.Repeat(repeated, 200_000)) + "\nLOG_LEVEL=info");

        facts.Variables.Select(v => v.Name).ShouldBe(["BLOB", "LOG_LEVEL"]);
        facts.Variables[0].Value.ShouldBeNull();
        facts.Values.Keys.ShouldNotContain(k => k.StartsWith(PackageFactKeys.InspectorFailedPrefix));
    }

    [Fact]
    public async Task ControlCharacters_AreNeverStored() => (await OnlyAsync("TITLE=a\0b")).Value.ShouldBeNull("PostgreSQL refuses a null character in jsonb, which would fail the push");

    // === what is stored and sent ===

    [Fact]
    public async Task APackageWithNothingNew_IsStoredByteForByteAsBefore()
    {
        var facts = await Inspect.ZipAsync(("index.html", "<html/>"));

        PackageFactsJson.Serialize(facts).ShouldBe("""{"Values":{"archive.wrapped":"false","archive.root":"","files.count":"1","marker.index-html":"true","marker.index-html.dir":".","package.scripts":"none"}}""");
    }

    [Fact]
    public async Task Findings_AreStoredByName_AndReadBackTheSame()
    {
        var json = PackageFactsJson.Serialize(await ExampleAsync("STRIPE_SECRET_KEY="));

        json.ShouldContain("""{"Name":"STRIPE_SECRET_KEY","Kind":"Person","Secret":true,"BuildTime":false,"NamesLocalhost":false,"Value":null,"Source":{"File":".env.example","Line":1},"Confidence":"Medium","NeedsPerson":true}""");
        PackageFactsJson.Serialize(PackageFactsJson.Deserialize(json)).ShouldBe(json);
    }

    [Fact]
    public void FactsStoredBefore_StillRead()
    {
        var facts = PackageFactsJson.Deserialize("""{"Values":{"files.count":"1"}}""");

        facts.Get(PackageFactKeys.FilesCount).ShouldBe("1");
        facts.Variables.ShouldBeNull();
        facts.Findings.ShouldBeNull();
    }

    private static Task<PackageFacts> ExampleAsync(string text) => Inspect.RunAsync(TestArchives.Zip((".env.example", text)), BuiltInPackageFormat.Zip);

    private static async Task<PackageVariable> OnlyAsync(string line) => (await ExampleAsync(line)).Variables.Single();
}
