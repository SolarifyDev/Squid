using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors.Parts;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>The programs a project runs as, read from its files, over real archives. Whole projects are in <see cref="ProjectSampleGoldenTests"/>.</summary>
public class PartsInspectorTests
{
    private const string Image = "FROM node:24\n";

    private static Task<PackageFacts> OfFilesAsync(string files) => Inspect.ZipAsync(files.Split(' ').Select(f => (f, Image)).ToArray());

    private static Task<PackageFacts> ComposeAsync(string services, params (string, string)[] more) => Inspect.ZipAsync([("compose.yaml", "services:\n" + services), ("Dockerfile", Image), .. more]);

    private static Task<PackageFacts> WrittenAsync(string parts) => Inspect.ZipAsync(("squid.yaml", "parts:\n" + parts), ("Dockerfile", Image), ("Dockerfile.worker", Image));

    private static string Names(PackageFacts facts) => facts.Parts == null ? null : string.Join(' ', facts.Parts.Select(p => p.Name));

    private static string[] Values(PackageFacts facts, string key) => (facts.Findings ?? []).Where(f => f.Key == key).Select(f => f.Value).ToArray();

    // === Dockerfiles ===

    [Theory]
    [InlineData("WebApiDockerfile WorkerDockerfile", "web-api worker")]
    [InlineData("Dockerfile Dockerfile.worker", "app worker")]
    [InlineData("api.Dockerfile smart_helper.dockerfile", "api smart-helper")]
    [InlineData("apps/api/Dockerfile apps/web/Dockerfile", "api web")]
    [InlineData("docker/Dockerfile.api docker/Dockerfile.web", "api web")]
    [InlineData("shop/docker/Dockerfile blog/docker/Dockerfile", "blog shop")]
    [InlineData("a/api/Dockerfile b/api/Dockerfile", "api api-2")]
    [InlineData("Dockerfile.3d Dockerfile.api", "app-3d api")]
    [InlineData("Dockerfile", null)]
    [InlineData("WebApiDockerfile", null)]
    [InlineData("Dockerfile Dockerfile.dev Dockerfile.api.prod", null)]
    [InlineData("Dockerfile Dockerfile.api.dockerignore Dockerfile.md Dockerfile.j2", null)]
    [InlineData("Dockerfile .devcontainer/Dockerfile tests/Dockerfile examples/a/Dockerfile", null)]
    [InlineData("Dockerfile node_modules/x/Dockerfile", null)]
    public async Task Dockerfiles_WithNamesOrFoldersOfTheirOwn_AreParts(string files, string parts) => Names(await OfFilesAsync(files)).ShouldBe(parts);

    [Fact]
    public async Task AFileThatStartsFromNothing_IsNoDockerfile()
    {
        var facts = await Inspect.ZipAsync(("Dockerfile", Image), ("AboutTheDockerfile", "How we build"));

        (facts.Parts, facts.Findings).ShouldBe((null, null));
    }

    [Theory]
    [InlineData("WebApiDockerfile", false)]
    [InlineData("WebApiDockerfile WorkerDockerfile", true)]
    [InlineData("Dockerfile WebApiDockerfile WorkerDockerfile", false)]
    public async Task ANamedDockerfile_IsTold_AndAsksOnlyWhenThereIsAChoice(string files, bool asks)
    {
        var facts = await OfFilesAsync(files);

        var named = facts.Findings.Where(f => f.Key == PackageFindingKeys.DockerfileNamed).ToList();
        named.Select(f => f.Value).ShouldBe(files.Split(' ').Where(f => f != "Dockerfile"));
        named.ShouldAllBe(f => f.NeedsPerson == asks);
        facts.Is(PackageFactKeys.MarkerDockerfile).ShouldBe(files.StartsWith("Dockerfile "), "a named one is not the project's Dockerfile, so the recipe stays as it was");
    }

    // What makes an image is never named by what uses it: only the names can tell, so each row is a guess that is worth making or not.
    [Theory]
    [InlineData("BaseDockerfile", "registry.example.com/shop-base:1", true)]
    [InlineData("SmartHelperBaseDockerfile", "node:24", true)]
    [InlineData("base/Dockerfile", "shop-base", true)]
    [InlineData("Dockerfile.runtime", "registry.example.com/shop/runtime:1", true)]
    [InlineData("ShopRuntimeDockerfile", "shop-runtime", true)]
    [InlineData("ShopRuntimeDockerfile", "--platform=linux/amd64 ${REGISTRY}/shop-runtime:${TAG}", true)]
    [InlineData("Dockerfile.node", "node:24", false)]
    [InlineData("Dockerfile.api", "registry.example.com/java-api", false)]
    [InlineData("Dockerfile.runtime", "${RUNTIME}", false)]
    [InlineData("ShopRuntimeDockerfile", "${SHOP_RUNTIME}", false)]
    [InlineData("DatabaseDockerfile", "node:24", false)]
    public async Task ADockerfileOthersStartFrom_IsNotOffered_ButNamed(string file, string image, bool isBase)
    {
        var facts = await Inspect.ZipAsync((file, "FROM debian\n"), ("ApiMainDockerfile", $"# api\nFROM {image}\n"), ("WorkerDockerfile", Image));

        facts.Parts.Exists(p => p.Dockerfile == file).ShouldBe(!isBase);
        Values(facts, PackageFindingKeys.DockerfileBase).ShouldBe(isBase ? [file] : []);
        Values(facts, PackageFindingKeys.DockerfileNamed).Contains(file).ShouldBe(!isBase);
    }

    [Fact]
    public async Task TheImageOfABase_HasToBePulled_AndIsToldOnce()
    {
        var facts = await Inspect.ZipAsync(("ShopBaseDockerfile", "FROM debian\n"), ("ApiDockerfile", "FROM node AS build\nFROM r.example.com/shop-base:2\n"), ("WorkerDockerfile", "FROM r.example.com/shop-base:2\n"));

        var image = facts.Findings.Single(f => f.Key == PackageFindingKeys.BaseImage);
        (image.Value, image.Source.File, image.Source.Line, image.NeedsPerson, image.Confidence).ShouldBe(("r.example.com/shop-base:2", "ApiDockerfile", 2, true, FindingConfidence.Medium));

        var made = facts.Findings.Single(f => f.Key == PackageFindingKeys.DockerfileBase);
        (made.Source.File, made.Source.Line).ShouldBe(("ApiDockerfile", 2));
    }

    [Theory]
    [InlineData("BaseDockerfile", "shop-base:1", true)]
    [InlineData("ShopBaseDockerfile", "shop-base:1", true)]
    [InlineData("ShopBaseDockerfile", "base:1", false)]
    [InlineData("ShopBaseDockerfile", "shop-base-tools:1", false)]
    public async Task TheImageOfABase_IsTheOneWhoseNameEndsWithItsWords(string file, string image, bool told)
    {
        Values(await Inspect.ZipAsync((file, "FROM debian\n"), ("ApiDockerfile", $"FROM {image}\n")), PackageFindingKeys.BaseImage).ShouldBe(told ? [image] : []);
    }

    [Fact]
    public async Task AStageOfTheSameFile_IsNoImage()
    {
        var facts = await Inspect.ZipAsync(("ShopBaseDockerfile", "FROM debian\n"), ("ApiDockerfile", "FROM node AS shop-base\nFROM shop-base\n"));

        Values(facts, PackageFindingKeys.BaseImage).ShouldBeEmpty();
    }

    // === Compose ===

    [Fact]
    public async Task AServiceBuiltFromThePackage_IsAPart_WithWhatItSays()
    {
        var facts = await ComposeAsync("  Web_App:\n    build: { context: ./web, dockerfile: ../docker/Web.Dockerfile, target: serve }\n    ports: [\"127.0.0.1:8080:3000/tcp\"]\n  jobs:\n    build: .\n    command: node jobs.js\n    expose: [9000]\n", ("docker/Web.Dockerfile", Image));

        var (web, jobs) = (facts.Parts[0], facts.Parts[1]);

        (web.Name, web.Dockerfile, web.Folder, web.Stage, web.Port, web.Public, web.Command, web.NeedsPerson).ShouldBe(("web-app", "docker/Web.Dockerfile", "web", "serve", 3000, true, null, false));
        (jobs.Name, jobs.Dockerfile, jobs.Folder, jobs.Stage, jobs.Port, jobs.Public, jobs.Command, jobs.NeedsPerson).ShouldBe(("jobs", "Dockerfile", ".", null, 9000, false, "node jobs.js", false));
        (web.Source.File, web.Source.Line, web.Confidence).ShouldBe(("compose.yaml", 3, FindingConfidence.High));
    }

    [Theory]
    [InlineData("\"8080:80\"", 80)]
    [InlineData("80", 80)]
    [InlineData("\"3000-3005\"", 3000)]
    [InlineData("\"53:53/udp\"", null)]
    [InlineData("{ target: 81, published: 8080 }", 81)]
    [InlineData("\"${PORT}\"", null)]
    [InlineData("\"99999\"", null)]
    public async Task ThePortInsideTheContainer_IsTheOneTaken(string port, int? expected)
    {
        (await ComposeAsync($"  a:\n    build: .\n    ports: [{port}]\n  b:\n    build: .\n")).Parts[0].Port.ShouldBe(expected);
    }

    [Theory]
    [InlineData("command: node a.js", "node a.js", false)]
    [InlineData("command: [node, a.js, 'two words', \"it's\"]", "node a.js 'two words' 'it'\\''s'", false)]
    [InlineData("command: node a.js --token abc", null, true)]
    [InlineData("command: [node, a.js, --password, hunter2]", null, true)]
    [InlineData("command: node ${FILE}", null, true)]
    [InlineData("command: *start", null, true)]
    [InlineData("command: |\n      node a.js\n      node b.js", null, true)]
    [InlineData("entrypoint: ./run.sh", null, true)]
    [InlineData("restart: always", null, false)]
    public async Task ACommandThatIsNotTold_LeavesThePartIncomplete(string line, string command, bool leftOut)
    {
        var part = (await ComposeAsync($"  a:\n    build: .\n    {line}\n  b:\n    build: .\n")).Parts[0];

        (part.Command, part.CommandLeftOut, part.NeedsPerson).ShouldBe((command, leftOut, leftOut));
    }

    [Theory]
    [InlineData("  b:\n    image: redis\n")]
    [InlineData("  b:\n    build: .\n    profiles: [tools]\n")]
    [InlineData("  b:\n    build: ../other\n")]
    [InlineData("  b:\n    build: https://example.com/other.git\n")]
    [InlineData("  b:\n    build: .\n  c: [\n")]
    public async Task WithOneServiceOfTheProjectLeft_ThereAreNoParts(string other) => (await ComposeAsync("  a:\n    build: .\n" + other)).Parts.ShouldBeNull();

    [Theory]
    [InlineData("{ context: ., dockerfile: Missing.Dockerfile }")]
    [InlineData("{ context: ., dockerfile_inline: FROM node }")]
    public async Task ADockerfileThatIsNotThere_IsLeftToAPerson(string build)
    {
        var part = (await ComposeAsync($"  a:\n    build: {build}\n  b:\n    build: .\n")).Parts[0];

        (part.Dockerfile, part.NeedsPerson).ShouldBe((null, true));
    }

    [Fact]
    public async Task OnlyTheVariablesThatDiffer_AreThePartsOwn_AndNoSecretIsKept()
    {
        var facts = await ComposeAsync("  a:\n    build: .\n    environment: { ROLE: Api, LOG: info, API_TOKEN: abc123 }\n  b:\n    build: .\n    environment: [ROLE=Worker, LOG=info]\n  c:\n    build: .\n    environment: { LOG: info }\n");

        facts.Parts.Select(p => p.Variables == null ? null : string.Join(' ', p.Variables.Select(v => $"{v.Name}={v.Value}:{v.Secret}"))).ShouldBe(["ROLE=Api:False API_TOKEN=:True", "ROLE=Worker:False", null]);
        PackageFactsJson.Serialize(facts).ShouldNotContain("abc123");
    }

    // === Procfile ===

    [Theory]
    [InlineData("web: node a.js\nworker: node b.js\n", "web worker")]
    [InlineData("web: node a.js\nrelease: node migrate.js\n", null)]
    [InlineData("web: node a.js\n", null)]
    public async Task ProcessesThatStayUp_AreParts(string procfile, string parts)
    {
        var facts = await Inspect.ZipAsync(("Procfile", procfile), ("Dockerfile", Image));

        Names(facts).ShouldBe(parts);
        facts.Parts?.Select(p => (p.Command, p.Public, p.Dockerfile)).ShouldBe([("node a.js", true, "Dockerfile"), ("node b.js", false, "Dockerfile")]);
    }

    [Fact]
    public async Task AProcessWithASecretInItsCommand_IsNotComplete()
    {
        var facts = await Inspect.ZipAsync(("Procfile", "web: node a.js\nworker: TOKEN=ghp_4711abcdefgh node b.js\n"));

        (facts.Parts[1].Command, facts.Parts[1].CommandLeftOut, facts.Parts[1].NeedsPerson, facts.Parts[1].Dockerfile).ShouldBe((null, true, true, null));
        facts.Parts[0].NeedsPerson.ShouldBeFalse();
    }

    // === squid.yaml ===

    [Fact]
    public async Task WhatTheAuthorWrote_IsTakenAsItIs_AlsoForOnePart()
    {
        var part = (await WrittenAsync("  worker:\n    dockerfile: ./Dockerfile.worker\n    folder: ./\n    stage: run\n    command: node w.js\n    port: 8080\n    public: false\n    health: { path: /ok }\n    variables: { ROLE: Worker, API_TOKEN: abc123 }\n")).Parts.Single();

        (part.Name, part.Dockerfile, part.Folder, part.Stage, part.Command, part.Port, part.Public).ShouldBe(("worker", "Dockerfile.worker", ".", "run", "node w.js", 8080, false));
        (part.HealthPath, part.NeedsPerson, part.Confidence, part.Source.File, part.Source.Line).ShouldBe(("/ok", false, FindingConfidence.High, "squid.yaml", 3));
        part.Variables.Select(v => (v.Name, v.Value, v.Secret)).ShouldBe([("ROLE", "Worker", false), ("API_TOKEN", null, true)]);
    }

    [Fact]
    public async Task OnlyThePublicPart_IsSaidToGetItsPortFromSquid()
    {
        var facts = await WrittenAsync("  web:\n    public: true\n    variables: { PORT: 3000, NODE_ENV: test }\n  worker:\n    public: false\n    variables: { PORT: 3000 }\n");

        facts.Parts.SelectMany(p => p.Variables.Select(v => (p.Name, v.Name, v.Kind, v.Value))).ShouldBe([("web", "PORT", PackageVariableKind.Platform, null), ("web", "NODE_ENV", PackageVariableKind.Person, null), ("worker", "PORT", PackageVariableKind.Person, null)]);
        facts.Is(PackageFactKeys.PortNamed).ShouldBeTrue();
    }

    [Fact]
    public async Task ACommandWithASecret_IsNotKept_AlsoFromTheAuthor()
    {
        var part = (await WrittenAsync("  a:\n    command: node a.js --token abc\n")).Parts.Single();

        (part.Command, part.CommandLeftOut, part.NeedsPerson, part.Dockerfile).ShouldBe((null, true, true, "Dockerfile"));
    }

    [Theory]
    [InlineData("  Api: { port: 80 }\n", "'Api' (line 2) cannot be the name of a part")]
    [InlineData("  this-name-is-longer-than-thirty: { port: 80 }\n", "at most 30")]
    [InlineData("  a: { port: web }\n", "'port' of the part 'a' (line 2) is not a port")]
    [InlineData("  a: { port: 70000 }\n", "is not a port")]
    [InlineData("  a: { public: maybe }\n", "true or false")]
    [InlineData("  a: { dockerFile: x }\n", "'dockerFile' of the part 'a' (line 2) is not a setting of a part")]
    [InlineData("  a: { dockerfile: ../Dockerfile }\n", "inside the project")]
    [InlineData("  a: { dockerfile: Missing }\n", "names the Dockerfile 'Missing', which is not in the project")]
    [InlineData("  a: worker\n", "has to be a list of settings")]
    [InlineData("  - a\n", "by the name of each part")]
    [InlineData("  a: *other\n", "by the name of each part")]
    public async Task AMistakeOfTheAuthor_IsSaid_AndNothingIsGuessedInstead(string parts, string says)
    {
        var facts = await WrittenAsync(parts);

        facts.Get(PackageFactKeys.SquidPartsError).ShouldContain(says);
        facts.Parts.ShouldBeNull("the two Dockerfiles would be parts, but that is not what the author wrote");
    }

    [Fact]
    public async Task MorePartsThanAreKept_AreAMistakeOfTheAuthor()
    {
        (await WrittenAsync(string.Concat(Enumerable.Range(1, 11).Select(i => $"  p{i}: {{ port: 80 }}\n")))).Get(PackageFactKeys.SquidPartsError).ShouldContain("more than 10");
        (await WrittenAsync(string.Concat(Enumerable.Range(1, 10).Select(i => $"  p{i}: {{ port: 80 }}\n")))).Parts.Count.ShouldBe(10);
    }

    // === All together ===

    [Fact]
    public async Task OneSourceSaysIt_TheSurestThereIs()
    {
        (string, string)[] files = [("Procfile", "p1: a\np2: b\n"), ("Dockerfile.d1", Image), ("Dockerfile.d2", Image), ("compose.yaml", "services:\n  c1: { build: . }\n  c2: { build: . }\n"), ("squid.yaml", "parts:\n  s1: { port: 80 }\n")];

        var found = new List<string>();

        for (var count = 1; count <= files.Length; count++) found.Add(Names(await Inspect.ZipAsync(files[..count])));

        found.ShouldBe(["p1 p2", "p1 p2", "d1 d2", "c1 c2", "s1"]);
    }

    [Fact]
    public async Task ManyParts_AreCut_AndThatIsSaid()
    {
        var facts = await OfFilesAsync(string.Join(' ', Enumerable.Range(1, 12).Select(i => $"Dockerfile.p{i}")));

        facts.Parts.Count.ShouldBe(PartsInspector.MaxParts);
        Values(facts, PackageFindingKeys.PartsTruncated).ShouldBe(["12"]);
    }

    [Theory]
    [InlineData("squid.yaml", "parts:\n  api: { dockerfile: z/ApiDockerfile }\n")]
    [InlineData("compose.yaml", "services:\n  api: { build: { context: ., dockerfile: z/ApiDockerfile } }\n  web: { build: { context: ., dockerfile: z/WebDockerfile } }\n")]
    public async Task InAVeryLargeProject_NoDockerfileIsCalledMissing(string file, string text)
    {
        var many = Enumerable.Range(0, PackageArchiveScanner.MaxRetainedNames).Select(i => ($"a/{i}", "x"));

        var facts = await Inspect.ZipAsync([(file, text), .. many, ("z/ApiDockerfile", Image), ("z/WebDockerfile", Image)]);

        facts.Parts[0].Dockerfile.ShouldBe("z/ApiDockerfile");
        facts.Get(PackageFactKeys.SquidPartsError).ShouldBeNull();
    }

    // Facts have a limit. A list of some of the parts would look like all of them.
    [Fact]
    public async Task PartsThatDoNotFit_AreLeftOutAsAWhole()
    {
        var services = string.Concat(Enumerable.Range(0, 10).Select(p => $"  p{p}:\n    build: .\n    environment:\n" + string.Concat(Enumerable.Range(0, 20).Select(v => $"      {new string('N', 100)}_{p}_{v}: a\n"))));

        var facts = await ComposeAsync(services);

        facts.Is(PackageFactKeys.FactsTruncated).ShouldBeTrue();
        facts.Parts.ShouldBeNull();
    }

    [Fact]
    public void AProjectThatIsOneApp_IsStoredAsBefore()
    {
        PackageFactsJson.Serialize(new PackageFacts()).ShouldBe("""{"Values":{}}""");
    }
}
