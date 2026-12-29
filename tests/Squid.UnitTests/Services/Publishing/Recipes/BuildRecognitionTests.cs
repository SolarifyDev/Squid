using System.Linq;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>What Squid decides to build, over real archives read by the real inspectors.</summary>
public class BuildRecognitionTests
{
    private const string Lock = "package-lock.json";
    private const string Starts = """{ "scripts": { "start": "node ." } }""";

    // === Node version ===

    [Theory]
    [InlineData(null, 24, true)]
    [InlineData("*", 24, true)]
    [InlineData("lts/*", 24, true)]
    [InlineData(">=18", 24, true)]
    [InlineData(">= 18.17.0", 24, true)]
    [InlineData("22", 22, true)]
    [InlineData("v22.4.1", 22, true)]
    [InlineData("22.x", 22, true)]
    [InlineData("^22.12.0 || >=24.0.0", 24, true)]
    [InlineData("^20.19.0 || ^22.12.0", 22, true)]
    [InlineData(">=18 <23", 22, true)]
    [InlineData(">=18.0.0 <24.0.0", 22, true)]
    [InlineData(">=18 <24.5", 24, true)]
    [InlineData("18 - 22", 22, true)]
    [InlineData(">22", 24, true)]
    [InlineData("lts/jod", 22, true)]
    [InlineData("18", 22, false)]
    [InlineData("20.x", 22, false)]
    [InlineData("^18 || ^20", 22, false)]
    [InlineData(">=16 <21", 22, false)]
    [InlineData("lts/iron", 22, false)]
    [InlineData("23", 24, false)]
    [InlineData(">=26", 24, false)]
    [InlineData("99999999999999999999", 24, false)]
    [InlineData("whatever; rm -rf /", 24, false)]
    public void TheNodeVersion_IsTheNewestThatFits_ElseTheNearest(string asked, int release, bool fits) => NodeVersionChoice.For(asked).ShouldBe(((NodeRelease)release, fits));

    // So that a later default of Squid's moves no app that is there.
    [Theory]
    [InlineData(null, "22", 22)]
    [InlineData(">=18", "22", 22)]
    [InlineData("*", "22", 22)]
    [InlineData("22 || 24", "22", 22)]
    [InlineData("24", "22", 24)]
    [InlineData("lts/*", "22", 24)]
    [InlineData("18", "24", 22)]
    [InlineData(null, "20", 24)]
    [InlineData(null, "no version", 24)]
    [InlineData(null, null, 24)]
    public void AnApp_KeepsItsNodeVersion_WhereTheProjectAllowsIt(string asked, string before, int release) => ((int)NodeVersionChoice.For(asked, before).Release).ShouldBe(release);

    [Theory]
    [InlineData("node 24", "24")]
    [InlineData("python 3.12", null)]
    [InlineData("node", null)]
    [InlineData("node 24 x", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void WhatAnAppWasBuiltWith_IsReadForItsLanguageAlone(string kept, string version) => BuildRuntime.VersionOf(kept, "node").ShouldBe(version);

    [Fact]
    public async Task AFileThatPinsTheVersion_ComesBeforeTheRangeInPackageJson()
    {
        const string package = """{ "engines": { "node": ">=18" }, "scripts": { "start": "node ." } }""";

        var pinned = await ReadAsync(("package.json", package), (Lock, ""), (".nvmrc", "20.1.0\n"));
        var range = await ReadAsync(("package.json", package), (Lock, ""));

        Shown(pinned, BuildChoiceNames.Node).ShouldBe(("22", "20.1.0", ".nvmrc", 1));
        Shown(range, BuildChoiceNames.Node).ShouldBe(("24", null, "package.json", null));
        pinned.Choices.NodeIsNotTheOneAsked.ShouldBeTrue();
        range.Choices.NodeIsNotTheOneAsked.ShouldBeFalse();
    }

    // === Site or app ===

    [Theory]
    [InlineData("""{ "scripts": { "start": "ng serve", "build": "ng build" }, "dependencies": { "@angular/core": "20" } }""", BuildKind.Site)]
    [InlineData("""{ "scripts": { "start": "react-scripts start", "build": "react-scripts build" }, "dependencies": { "react-scripts": "5" } }""", BuildKind.Site)]
    [InlineData("""{ "scripts": { "dev": "vite", "build": "vite build" }, "devDependencies": { "vite": "7" } }""", BuildKind.Site)]
    [InlineData("""{ "scripts": { "start": "node server.js", "build": "vite build" }, "dependencies": { "express": "5" }, "devDependencies": { "vite": "7" } }""", BuildKind.App)]
    [InlineData("""{ "scripts": { "start": "next start", "build": "next build" }, "dependencies": { "next": "16" } }""", BuildKind.App)]
    [InlineData("""{ "scripts": { "start": "node .", "build": "tsc" } }""", BuildKind.App)]
    [InlineData("""{ "scripts": { "build": "node make.js" } }""", BuildKind.Site)]
    public async Task TheFramework_SaysWhetherItIsASite_BeforeTheStartScript(string package, BuildKind kind)
    {
        var build = await ReadAsync(("package.json", package), (Lock, ""), ("index.html", ""));

        build.Problem.ShouldBeNull();
        build.Choices.Kind.ShouldBe(kind);
        build.Shown.Any(c => c.Name == BuildChoiceNames.Start).ShouldBe(kind == BuildKind.App);
    }

    // === The other choices ===

    [Theory]
    [InlineData("""{ "scripts": { "start": "node .", "start:prod": "node dist" } }""", "", AppStart.StartProdScript, "start:prod", "package.json")]
    [InlineData(Starts, "", AppStart.StartScript, "start", "package.json")]
    [InlineData("{}", "server.js", AppStart.ServerJs, "server.js", "server.js")]
    [InlineData("{}", "index.js", AppStart.IndexJs, "index.js", "index.js")]
    [InlineData("{}", "app.js", AppStart.AppJs, "app.js", "app.js")]
    public async Task TheStart_IsShownWithItsSource(string package, string file, AppStart start, string value, string source)
    {
        var build = await ReadAsync(("package.json", package), (file.Length > 0 ? file : "x", ""));

        build.Choices.Start.ShouldBe(start);
        Shown(build, BuildChoiceNames.Start).ShouldBe((value, null, source, null));
    }

    [Theory]
    [InlineData("package-lock.json", BuildPackageManager.Npm, true, "npm")]
    [InlineData("npm-shrinkwrap.json", BuildPackageManager.Npm, true, "npm")]
    [InlineData("bun.lock", BuildPackageManager.Bun, true, "bun")]
    [InlineData("pnpm-lock.yaml", BuildPackageManager.Pnpm, true, "pnpm")]
    [InlineData("", BuildPackageManager.Npm, false, "npm")]
    public async Task ThePackageManager_IsShownWithItsLockFile_AndNoLockFileIsNoReasonToRefuse(string file, BuildPackageManager manager, bool hasLock, string value)
    {
        var build = await ReadAsync(("package.json", """{ "scripts": { "start": "tsx a.ts", "build": "x" }, "devDependencies": { "tsx": "4" } }"""), (file.Length > 0 ? file : "x", ""));

        build.Choices.ShouldBe(new BuildChoices { PackageManager = manager, HasLockFile = hasLock, HasBuildScript = true, StartNeedsDevelopmentPackages = true });
        Shown(build, BuildChoiceNames.PackageManager).ShouldBe((value, null, hasLock ? file : null, null));
    }

    // === When it says no ===

    [Theory]
    [InlineData("package.json={", "not valid JSON")]
    [InlineData("package.json=" + Starts + "\npnpm-lock.yaml=lockfileVersion: 5.4", "\"packageManager\": \"pnpm@7.33.7\"")]
    [InlineData("package.json=" + Starts + "\npnpm-lock.yaml=lockfileVersion: '6.0'", "\"packageManager\": \"pnpm@8.15.9\"")]
    [InlineData("package.json=" + Starts + "\npnpm-lock.yaml=\npnpm-workspace.yaml=registry: https://npm.acme.example/", "pnpm-workspace.yaml names the private registry 'npm.acme.example'")]
    [InlineData("package.json=" + Starts + "\nyarn.lock=", "which yarn made yarn.lock")]
    [InlineData("package.json=" + Starts + "\nyarn.lock=  version: 4", "\"packageManager\": \"yarn@2.4.3\"")]
    [InlineData("package.json=" + Starts + "\nyarn.lock=  version: 6", "\"packageManager\": \"yarn@3.8.7\"")]
    [InlineData("package.json=" + Starts + "\nyarn.lock=  version: 10", "\"packageManager\": \"yarn@4.19.0\"")]
    [InlineData("package.json=" + Starts + "\nyarn.lock=  version: 8\n.yarnrc.yml=npmAuthToken: x", ".yarnrc.yml names the private registry 'registry.yarnpkg.com'")]
    [InlineData("package.json={}", "how the app starts")]
    [InlineData("""package.json={ "scripts": { "start": "bun run server.ts" } }""", "start script runs bun")]
    [InlineData("""package.json={ "scripts": { "start": "npm run serve", "serve": "bunx serve" } }""", "start script runs bun")]
    [InlineData("""package.json={ "scripts": { "build": "vite build" }, "devDependencies": { "vite": "7" } }""" + "\nrequirements.txt=django", "runs with django (requirements.txt)")]
    [InlineData("""package.json={ "devDependencies": { "vite": "7" } }""", "no 'build' script")]
    [InlineData("package.json=" + Starts + "\n.npmrc=@acme:registry=https://npm.acme.example/", "'npm.acme.example'")]
    [InlineData("package.json=" + Starts + "\nweb/package.json=" + Starts, "the one at the top, 'web'")]
    [InlineData("package.json={}\napi/package.json=" + Starts + "\nweb/package.json=" + Starts, "'api', 'web'")]
    [InlineData("package.json=" + Starts + "\n.gitmodules=path = shared", "'shared' is a git submodule")]
    public async Task WhatCannotBeBuilt_IsRefusedWithItsReason(string files, string says)
    {
        var build = await ReadAsync(files.Split('\n').Select(f => (f[..f.IndexOf('=')], f[(f.IndexOf('=') + 1)..])).ToArray());

        build.Problem.ShouldContain(says);
        build.Choices.ShouldBeNull();
    }

    [Theory]
    [InlineData(".npmrc=//registry.npmjs.org/:_authToken=${NPM_TOKEN}")]
    [InlineData("packages/a/package.json={}\npackages/a/index.js=\npackages/b/package.json={}\npackages/b/index.js=")]
    [InlineData("client/package.json={}")]
    [InlineData("bun.lock=")]
    public async Task WhatOnlyLooksLikeAProblem_IsNoReasonToRefuse(string files)
    {
        var more = files.Split('\n').Select(f => (f[..f.IndexOf('=')], f[(f.IndexOf('=') + 1)..]));

        (await ReadAsync([("package.json", Starts), .. more])).Problem.ShouldBeNull();
    }

    // Without a number the version was uploaded before Squid looked for it, or is not known: pnpm itself says then what it cannot read.
    [Theory]
    [InlineData("""{ "scripts": { "start": "node server.js" }, "packageManager": "pnpm@8.15.9" }""", "lockfileVersion: '6.0'")]
    [InlineData(Starts, "lockfileVersion: '9.0'")]
    [InlineData(Starts, "")]
    public async Task ALockFilePnpmCanRead_OrThatNamesItsPnpm_IsBuilt(string package, string lockFile) => (await ReadAsync(("package.json", package), ("pnpm-lock.yaml", lockFile))).Problem.ShouldBeNull();

    [Theory]
    [InlineData(null, "# yarn lockfile v1", null, BuildPackageManager.YarnClassic, true)]
    [InlineData(null, "  version: 8", null, BuildPackageManager.Yarn, true)]
    [InlineData("yarn@4.19.0", "  version: 10", null, BuildPackageManager.Yarn, true)]
    [InlineData(null, "  version: 6", "yarnPath: .yarn/releases/yarn-3.8.7.cjs", BuildPackageManager.Yarn, true)]
    [InlineData("yarn@3.8.7", null, null, BuildPackageManager.Yarn, false)]
    public async Task WhichYarn_IsToldByItsLockFile(string named, string lockFile, string settings, BuildPackageManager manager, bool hasLock)
    {
        var package = System.Text.Json.JsonSerializer.Serialize(new { packageManager = named, scripts = new { start = "node server.js" } });
        var build = await ReadAsync([("package.json", package), .. new[] { ("yarn.lock", lockFile), (".yarnrc.yml", settings) }.Where(f => f.Item2 != null)]);

        build.Problem.ShouldBeNull();
        build.Choices.ShouldBe(new BuildChoices { PackageManager = manager, HasLockFile = hasLock });
        Shown(build, BuildChoiceNames.PackageManager).Value.ShouldBe("yarn");
    }

    // Of a very large package not all names are known, so the submodule's files may be there.
    [Theory]
    [InlineData(FindingConfidence.High, true)]
    [InlineData(FindingConfidence.Low, false)]
    public async Task OnlyASubmoduleThatIsSurelyMissing_IsAReasonToRefuse(FindingConfidence confidence, bool refused)
    {
        var facts = await Inspect.ZipAsync(("package.json", Starts), (".gitmodules", "path = shared"));

        facts.Findings.Single(f => f.Key == PackageFindingKeys.SubmoduleMissing).Confidence = confidence;

        (BuildRecognition.Read(facts).Problem != null).ShouldBe(refused);
    }

    // A version uploaded before the lock file was recorded.
    [Fact]
    public async Task AnOlderUpload_IsAskedForAgain()
    {
        var facts = await Inspect.ZipAsync(("package.json", Starts));

        facts.Values.Remove(PackageFactKeys.NodeLockFile);

        BuildRecognition.Read(facts).Problem.ShouldContain("Upload it again");
    }

    private static async Task<RecognisedBuild> ReadAsync(params (string, string)[] files) => BuildRecognition.Read(await Inspect.ZipAsync(files));

    private static (string Value, string Asked, string File, int? Line) Shown(RecognisedBuild build, string name)
    {
        var choice = build.Shown.Single(c => c.Name == name);

        return (choice.Value, choice.Asked, choice.Source?.File, choice.Source?.Line);
    }
}
