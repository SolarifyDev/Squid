using System.Linq;
using System.Text;
using Squid.Core.Services.Packages.BuiltIn;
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

    [Theory]
    [InlineData("environment: *env", 4, null)]
    [InlineData("environment:\n      <<: *env\n      REGION: eu", 5, null)]
    [InlineData("environment:\n      <<: [*env, *env]", 5, null)]
    [InlineData("environment:\n      - *env", 5, null)]
    [InlineData("<<: *env", 4, null)]
    [InlineData("env_file: ./web.env", 4, "./web.env")]
    [InlineData("env_file:\n      - web.env", 5, "web.env")]
    [InlineData("env_file:\n      - path: web.env\n        required: false", 5, "web.env")]
    public async Task VariablesKeptSomewhereElse_AreSaidToBeMissing(string lines, int line, string file)
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", $"services:\n  web:\n    build: .\n    {lines}\nx-env: &env\n  LOG_LEVEL: info\n"));

        var finding = facts.Findings.First(f => f.Key == PackageFindingKeys.VariablesElsewhere);

        finding.ShouldSatisfyAllConditions(f => f.Value.ShouldBe(file), f => f.Source.File.ShouldBe("compose.yaml"), f => f.Source.Line.ShouldBe(line), f => f.NeedsPerson.ShouldBeTrue());
        (facts.Variables ?? []).ShouldNotContain(v => v.Name == "LOG_LEVEL", "an alias is never followed");
    }

    [Theory]
    [InlineData("web: *all", 1)]
    [InlineData("web:\n    <<: *all", 1)]
    [InlineData("db:\n    image: postgres\n    environment: *all", 0)]
    [InlineData("db:\n    image: postgres\n    env_file: db.env", 0)]
    [InlineData("web:\n    build: .\n    logging: *all", 0)]
    public async Task VariablesKeptSomewhereElse_AreSaid_OnlyForWhatMayBeTheApp(string service, int expected)
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", $"services:\n  {service}\nx-all: &all\n  a: b\n"));

        Values(facts, PackageFindingKeys.VariablesElsewhere).Count().ShouldBe(expected);
    }

    [Fact]
    public async Task AVariableWhoseValueIsAnAlias_IsAskedFor()
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", "x-level: &level info\nservices:\n  web:\n    build: .\n    environment:\n      LOG_LEVEL: *level\n"));

        facts.Variables.Single().ShouldSatisfyAllConditions(v => v.Name.ShouldBe("LOG_LEVEL"), v => v.Value.ShouldBeNull(), v => v.NeedsPerson.ShouldBeTrue());
    }

    [Fact]
    public async Task ABuildThatIsAnAlias_IsStillABuild()
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", "x-build: &build\n  context: .\nservices:\n  web:\n    build: *build\n    environment: { REGION: eu }\n"));

        Values(facts, PackageFindingKeys.ComposeBuild).ShouldBe(["web"]);
        facts.Variables.Single().Name.ShouldBe("REGION");
    }

    [Fact]
    public async Task AVariableNamedByAnAlias_IsLeftOut_AndTheOthersAreRead()
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", "x-name: &name LOG_LEVEL\nservices:\n  web:\n    build: .\n    environment:\n      REGION: eu\n      *name : info\n"));

        facts.Variables.Select(v => (v.Name, v.Value)).ShouldBe([("REGION", "eu")]);
        facts.Values.Keys.ShouldNotContain(k => k.StartsWith(PackageFactKeys.InspectorFailedPrefix));
    }

    [Fact]
    public async Task ManyFilesOfVariables_AreBounded()
    {
        var text = "services:\n  web:\n    build: .\n    env_file:\n" + string.Concat(Enumerable.Range(0, 1000).Select(i => $"      - {i}.env\n"));

        Values(await Inspect.ZipAsync(("compose.yaml", text)), PackageFindingKeys.VariablesElsewhere).Count().ShouldBe(ComposeFile.MaxVariablesElsewhere);
    }

    [Theory]
    [InlineData("LOG_LEVEL: ${LOG_LEVEL:-info}", PackageVariableKind.Default, false, "info", false)]
    [InlineData("LOG_LEVEL: ${LOG_LEVEL-info}", PackageVariableKind.Default, false, "info", false)]
    [InlineData("- LOG_LEVEL=${LEVEL:-info}", PackageVariableKind.Default, false, "info", false)]
    [InlineData("BACKEND: https://${BACKEND_HOST:-api.shop.io}/v1", PackageVariableKind.Default, false, "https://api.shop.io/v1", false)]
    [InlineData("REGION: ${AREA:-eu}-${SIDE:-west}", PackageVariableKind.Default, false, "eu-west", false)]
    [InlineData("GREETING_TEXT: ''", PackageVariableKind.Person, false, null, true)]
    [InlineData("GREETING_TEXT: ${GREETING_TEXT:-}", PackageVariableKind.Person, false, null, false)]
    [InlineData("API_TOKEN: ${API_TOKEN:-hunter4711}", PackageVariableKind.Person, true, null, true)]
    [InlineData("SOMETHING: ${SOMETHING:-hunter4711}", PackageVariableKind.Person, true, null, true)]
    [InlineData("LOG_LEVEL: ${LOG_LEVEL}", PackageVariableKind.Person, true, null, true)]
    [InlineData("LOG_LEVEL: ${LOG_LEVEL:?say one}", PackageVariableKind.Person, true, null, true)]
    [InlineData("LOG_LEVEL: ${LOG_LEVEL:-${OTHER}}", PackageVariableKind.Person, true, null, true)]
    [InlineData("LOG_LEVEL: $${LOG_LEVEL:-info}", PackageVariableKind.Person, true, null, true)]
    public async Task ADefaultInAComposeFile_IsTheValue(string line, PackageVariableKind kind, bool secret, string value, bool needsPerson)
    {
        var facts = await Inspect.ZipAsync(("compose.yaml", $"services:\n  web:\n    build: .\n    environment:\n      {line}\n"));

        facts.Variables.Single().ShouldSatisfyAllConditions(v => v.Kind.ShouldBe(kind), v => v.Secret.ShouldBe(secret), v => v.Value.ShouldBe(value), v => v.NeedsPerson.ShouldBe(needsPerson));
        PackageFactsJson.Serialize(facts).ShouldNotContain("4711");
    }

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

    [Fact]
    public async Task ManyProjectFiles_DoNotHideTheDockerfiles()
    {
        var projects = Enumerable.Range(0, PackageArchiveScanner.MaxPatternFiles).Select(i => ($"p{i:00}/a.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />" + new string(' ', 60_000)));

        var facts = await Inspect.ZipAsync([.. projects, ("x/Dockerfile", "FROM scratch"), ("y/Dockerfile", "FROM scratch")]);

        Values(facts, PackageFindingKeys.Dockerfile).ShouldBe(["x/Dockerfile", "y/Dockerfile"]);
        facts.Findings.Where(f => f.Key == PackageFindingKeys.Dockerfile).ShouldAllBe(f => f.NeedsPerson);
    }

    [Fact]
    public async Task BigProjectFiles_DoNotHideTheDockerfiles()
    {
        var project = "<Project Sdk=\"Microsoft.NET.Sdk\" />";

        var facts = await Inspect.ZipAsync(("a/a.csproj", project + new string(' ', PackageArchiveScanner.MaxPatternTextLength - project.Length)), ("x/Dockerfile", "FROM scratch"));

        Values(facts, PackageFindingKeys.Dockerfile).ShouldBe(["x/Dockerfile"]);
        Values(facts, PackageFindingKeys.Language).ShouldBe(["dotnet"]);
    }

    // === files too big to read ===

    [Theory]
    [InlineData(".env.example")]
    [InlineData("compose.yaml")]
    [InlineData("app.json")]
    [InlineData("Procfile")]
    [InlineData("go.mod")]
    public async Task AFileTooBigToRead_IsSaid_WhicheverInspectorWantsIt(string file)
    {
        var facts = await Inspect.ZipAsync((file, new string('#', PackageArchiveTextReader.MaxTextBytes + 1)), ("readme.md", "1"));

        facts.Get(PackageFactKeys.FilesOversized).ShouldBe(file);
    }

    private static IEnumerable<string> Values(PackageFacts facts, string key) => (facts.Findings ?? []).Where(f => f.Key == key).Select(f => f.Value);
}
