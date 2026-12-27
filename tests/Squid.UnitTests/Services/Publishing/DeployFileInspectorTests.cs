using System.Linq;
using System.Text;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What the files an author wrote for another host say (Compose, <c>Procfile</c>, <c>app.json</c>, a Dockerfile in a folder), over real archives. Whole projects are in <see cref="ProjectSampleGoldenTests"/>.</summary>
public class DeployFileInspectorTests
{
    // === Compose ===

    [Theory]
    [InlineData("postgres", "postgresql")]
    [InlineData("postgres:17", "postgresql")]
    [InlineData("registry.example.com:5000/library/postgres:17@sha256:abc", "postgresql")]
    [InlineData("pgvector/pgvector:pg17", "postgresql")]
    [InlineData("mariadb:11", "mysql")]
    [InlineData("postgres-exporter:1", null)]
    [InlineData("shop/postgres/admin", null)]
    [InlineData("${DB_IMAGE}", null)]
    [InlineData("postgres\n    build: .", null)]
    [InlineData("web\nx-templates:\n  b:\n    image: postgres", null)]
    public async Task AKnownImage_IsAService(string image, string expected)
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", $"services:\n  a:\n    image: {image}\n"));

        Values(facts, PackageFindingKeys.ComposeService).ShouldBe(expected == null ? [] : [expected]);
    }

    [Theory]
    [InlineData("services:\n  web:\n    build: .\n", false)]
    [InlineData("services:\n  web:\n    build: .\n  api:\n    build:\n      dockerfile: api.Dockerfile\n", true)]
    public async Task SeveralBuiltServices_NeedAPersonToChoose(string text, bool needsPerson)
    {
        var facts = await Inspect.ZipAsync(("docker-compose.yml", text));

        facts.Findings.Where(f => f.Key == PackageFindingKeys.ComposeBuild).ShouldAllBe(f => f.NeedsPerson == needsPerson);
        Values(facts, PackageFindingKeys.ComposeBuild).Count().ShouldBe(needsPerson ? 2 : 1);
    }

    [Fact]
    public async Task TheVariablesOfTheDatabaseBesideTheApp_AreNotTheApps()
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", "services:\n  web:\n    build: .\n    environment: { LOG_LEVEL: info }\n  db:\n    image: postgres\n    environment: { POSTGRES_USER: app }\n"));

        facts.Variables.Select(v => (v.Name, v.Source.File, v.Source.Line)).ShouldBe([("LOG_LEVEL", "compose.yaml", 4)]);
    }

    [Theory]
    [InlineData("services:\n  web:\n    build: .\n  x: [", 1)]
    [InlineData("- a", 0)]
    [InlineData("just text", 0)]
    public async Task ABrokenComposeFile_SaysSo_AndKeepsWhatCameBefore(string text, int built)
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", text));

        Values(facts, PackageFindingKeys.ComposeBroken).Count().ShouldBe(1);
        Values(facts, PackageFindingKeys.ComposeBuild).Count().ShouldBe(built);
        facts.Values.Keys.ShouldNotContain(k => k.StartsWith(PackageFactKeys.InspectorFailedPrefix));
    }

    [Fact]
    public async Task AHostileComposeFile_IsBounded()
    {
        var deep = "services:\n  web:\n    build: .\n    x: " + new string('[', 50_000);
        var many = new StringBuilder("services:\n");

        for (var i = 0; i < 1000; i++) many.Append($"  s{i}:\n    build: .\n");

        Values(await Inspect.ZipAsync(("compose.yaml", deep)), PackageFindingKeys.ComposeBroken).Count().ShouldBe(1);
        Values(await Inspect.ZipAsync(("compose.yaml", many.ToString())), PackageFindingKeys.ComposeBuild).Count().ShouldBe(ComposeFile.MaxServices);
    }

    [Theory]
    [InlineData("services:\n  web:\n    build: .\n    environment:\n      API_TOKEN: do-not-keep-4711\n")]
    [InlineData("services:\n  web:\n    build: .\n    environment:\n      - \"BACKEND=https://a:do-not-keep-4711@b/\"\n")]
    [InlineData("services:\n  web:\n    build: .\n    environment:\n      - \"do-not-keep-4711\"\n")]
    [InlineData("services:\n  db:\n    image: postgres\n    environment:\n      POSTGRES_PASSWORD: do-not-keep-4711\n")]
    public async Task ASecretInAComposeFile_IsNotKept(string text) => PackageFactsJson.Serialize(await Inspect.ZipAsync(("compose.yaml", text))).ShouldNotContain("4711");

    // === app.json ===

    [Fact]
    public async Task AppJson_SaysWhichValuesAreMade_AndWhichTheAppCanDoWithout()
    {
        var facts = await Inspect.ZipAsync(("app.json", """{"env":{"SIGNING":{"generator":"secret"},"MAIL_KEY":{"required":false},"REGION":{"value":"eu"},"TITLE":"Shop","N":5}}"""));

        facts.Variables.Select(v => (v.Name, v.Kind, v.Secret, v.Value, v.NeedsPerson)).ShouldBe([
            ("SIGNING", PackageVariableKind.RandomSecret, true, null, false),
            ("MAIL_KEY", PackageVariableKind.Person, true, null, false),
            ("REGION", PackageVariableKind.Default, false, "eu", false),
            ("TITLE", PackageVariableKind.Default, false, "Shop", false),
            ("N", PackageVariableKind.Person, false, null, true)
        ]);
    }

    [Fact]
    public async Task AppJson_GivesTheLineOfTheVariable_NotOfAnEarlierMention()
    {
        var facts = await Inspect.ZipAsync(("app.json", """
            {
              "name": "REGION",
              "env": { "REGION": "eu" }
            }
            """));

        facts.Variables.Single().Source.Line.ShouldBe(3);
    }

    [Theory]
    [InlineData("""{"env":{"A":"\ud800"}}""")]
    [InlineData("""{"expo":{"name":"app"}}""")]
    [InlineData("""{"env":["A"]}""")]
    [InlineData("[1]")]
    [InlineData("{")]
    public async Task AnotherKindOfAppJson_NamesNothing(string text)
    {
        var facts = await Inspect.ZipAsync(("app.json", text));

        facts.Variables.ShouldBeNull();
        facts.Values.Keys.ShouldNotContain(k => k.StartsWith(PackageFactKeys.InspectorFailedPrefix));
    }

    [Fact]
    public async Task TheExampleFile_IsPreferredToTheFilesThatSetAVariable()
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", "services:\n  web:\n    build: .\n    environment: { REGION: us }\n"), ("app.json", """{"env":{"REGION":"ap"}}"""), (".env.example", "REGION=eu"));

        facts.Variables.Select(v => (v.Value, v.Source.File)).ShouldBe([("eu", ".env.example")]);
    }

    // === Procfile ===

    [Theory]
    [InlineData("gunicorn main:app -w 4 -b 0.0.0.0:$PORT --keep-alive 5", true)]
    [InlineData("java -Dserver.port=$PORT -jar build/libs/shop-1.2.3.jar", true)]
    [InlineData("bundle exec puma -C config/puma.rb", true)]
    [InlineData("serve --password hunter2", false)]
    [InlineData("serve --api-key=hunter2", false)]
    [InlineData("dbPassword=hunter2 serve", false)]
    [InlineData("serve \"ghp_abcdefgh\"", false)]
    [InlineData("serve -u admin:hunter2", false)]
    [InlineData("serve postgres://u:hunter2@db/app", false)]
    [InlineData("serve 0cc0e6c35519bba620c9", false)]
    public async Task Command_IsKeptOnlyWithoutASecret(string command, bool kept) => (await Inspect.ZipAsync(("Procfile", "web: " + command))).Findings.Single().ShouldSatisfyAllConditions(f => f.Value.ShouldBe(kept ? command : null), f => f.NeedsPerson.ShouldBe(!kept));

    [Fact]
    public async Task Procfile_GivesTheCommands_WithoutACredentialInOne()
    {
        var facts = await Inspect.ZipAsync(("Procfile", "# processes\nweb: node server.js\nworker: TOKEN=ghp_4711abcdefgh node worker.js\n"));

        facts.Findings.Select(f => (f.Key, f.Value, f.Source.Line, f.NeedsPerson)).ShouldBe([("process.web", "node server.js", 2, false), ("process.worker", null, 3, true)]);
    }

    [Fact]
    public async Task ACommandThatIsTooLong_IsLeftOut_NotCut()
    {
        var facts = await Inspect.ZipAsync(("Procfile", "web: " + string.Join(' ', Enumerable.Repeat("run", 200))));

        facts.Findings.Single().ShouldSatisfyAllConditions(f => f.Value.ShouldBeNull(), f => f.NeedsPerson.ShouldBeTrue());
    }

    [Fact]
    public async Task OnlySoManyProcesses_AreKept()
    {
        var facts = await Inspect.ZipAsync(("Procfile", string.Join('\n', Enumerable.Range(0, 100).Select(i => $"p{i}: run"))));

        facts.Findings.Count.ShouldBe(ProcfileInspector.MaxProcesses);
    }

    // === a Dockerfile in a folder ===

    [Theory]
    [InlineData(new[] { "api/Dockerfile" }, new[] { "api/Dockerfile" }, false)]
    [InlineData(new[] { "api/Dockerfile", "web/Dockerfile" }, new[] { "api/Dockerfile", "web/Dockerfile" }, true)]
    [InlineData(new[] { "Dockerfile", "api/Dockerfile", "web/Dockerfile" }, new[] { "api/Dockerfile", "web/Dockerfile" }, false)]
    [InlineData(new[] { "node_modules/a/Dockerfile", "vendor/b/Dockerfile", "api/MyDockerfile" }, new string[0], false)]
    public async Task ADockerfileInAFolder_IsReported(string[] files, string[] expected, bool needsPerson)
    {
        var facts = await Inspect.ZipAsync([.. files.Select(f => (f, "FROM scratch")), ("readme.md", "1")]);

        Values(facts, PackageFindingKeys.Dockerfile).ShouldBe(expected);
        (facts.Findings ?? []).ShouldAllBe(f => f.NeedsPerson == needsPerson);
        facts.Is(PackageFactKeys.MarkerDockerfile).ShouldBe(files.Contains("Dockerfile"));
    }

    private static IEnumerable<string> Values(PackageFacts facts, string key) => (facts.Findings ?? []).Where(f => f.Key == key).Select(f => f.Value);
}
