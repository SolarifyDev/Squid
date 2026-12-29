using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: MEDIUM (mock). The functions of the real script that decide what reaches a build and what a failed one means, run by the real bash on real files, without Docker.
/// <see cref="PublishRecipeBuildDockerE2ETests"/> runs the whole script against Docker.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed class PublishRecipeBuildScriptE2ETests : PublishRecipeDockerTest, IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"squid-e2e-build-{Guid.NewGuid():N}");

    public PublishRecipeBuildScriptE2ETests() => Directory.CreateDirectory(_folder);

    [Theory]
    [InlineData("pnpm-workspace.yaml", "tokenHelper: /bin/x\n")]
    [InlineData(".yarnrc.yml", "npmAuthToken: x\n")]
    // A long file after its login
    public void ALoginAtTheTopOfALongFile_IsFound(string file, string login) => WhatIsKeptOf(file, login + string.Concat(Enumerable.Repeat("# a comment\n", 100_000))).ShouldBeNull();

    [Theory]
    [InlineData("legacy-peer-deps=true", true)]
    [InlineData("  engine-strict = true ", true)]
    [InlineData("ignore-scripts", true)]
    [InlineData("registry=https://registry.example/npm/", true)]
    [InlineData("@acme:registry = https://registry.example:8443/npm/", true)]
    [InlineData("auto-install-peers=false", true)]
    [InlineData("node-linker = hoisted", true)]
    [InlineData("shamefully-hoist=true", true)]
    [InlineData("public-hoist-pattern[]=*@types/node*", true)]
    [InlineData("hoist-pattern[]=\"!eslint\"", true)]
    [InlineData("node-linker=${SECRET}", false)]
    [InlineData("public-hoist-pattern[]=https://user:pass@x", false)]
    [InlineData("node-options=--require=/etc/x", false)]
    [InlineData("tokenHelper=/bin/x", false)]
    [InlineData("registry=https://user:pass@registry.example/", false)]
    [InlineData("registry=https://registry.example/?token=x", false)]
    [InlineData("registry=https://${HOST}/", false)]
    [InlineData("engine-strict=${SECRET}", false)]
    [InlineData("//registry.npmjs.org/:_authToken=x", false)]
    [InlineData("_auth=x", false)]
    [InlineData("_password=x", false)]
    [InlineData("cafile=/etc/passwd", false)]
    [InlineData("script-shell=/app/x", false)]
    [InlineData("# a comment", false)]
    [InlineData("engine-strict=true # x", false)]
    public void ALineOfNpmrc_IsKeptOnlyWhenItHoldsNoLogin(string line, bool kept) => WhatIsKeptOf(".npmrc", line).ShouldBe(kept ? line + "\n" : null);

    [Theory]
    [InlineData("VITE_A=1", true)]
    [InlineData("  export NEXT_PUBLIC_A = 'x y'", true)]
    [InlineData("VITE_EMPTY=", true)]
    [InlineData("SECRET=1", false)]
    [InlineData("MY_VITE_A=1", false)]
    [InlineData("vite_a=1", false)]
    [InlineData("#VITE_A=1", false)]
    [InlineData("VITE_=1", false)]
    [InlineData("A=1 VITE_B=2", false)]
    public void ALineOfEnv_IsKeptOnlyUnderAPublicName(string line, bool kept) => WhatIsKeptOf(".env.production", line).ShouldBe(kept ? line + "\n" : null);

    [Theory]
    [InlineData("VITE_A=1\r\nSECRET=2\r\nVITE_B=3\r\n", "VITE_A=1\n\nVITE_B=3\n")]
    [InlineData("VITE_A=1\rSECRET=2", "VITE_A=1\n")]
    [InlineData("VITE_A=1\0SECRET=2", "VITE_A=1\n")]
    [InlineData("VITE_A=\"one\nSECRET=2\ntwo\"\n", "VITE_A=\"one\n")]
    [InlineData("VITE_A=é中\nVITE_A=last", "VITE_A=é中\nVITE_A=last\n")]
    public void EveryLineEnd_StartsALineThatIsJudgedAlone(string content, string kept) => WhatIsKeptOf(".env", content).ShouldNotBeNull().Replace("\n\n", "\n").ShouldBe(kept.Replace("\n\n", "\n"));

    [Theory]
    [InlineData("[install]\nregistry = \"https://registry.example/\"\n", true)]
    [InlineData("[install.scopes]\nacme = { token = \"x\", url = \"https://registry.example/\" }\n", false)]
    [InlineData("[install]\nregistry = \"https://user:pass@registry.example/\"\n", false)]
    [InlineData("[install.scopes]\nacme = \"$npm_config\"\n", false)]
    public void TheSettingsOfBun_AreKeptAsAWhole_OrNotAtAll(string content, bool kept) => WhatIsKeptOf("bunfig.toml", content).ShouldBe(kept ? content : null);

    [Theory]
    [InlineData("packages:\n  - packages/*\ncatalog:\n  '@a/b': 1.0.0\n  tokens: ^2\noverrides:\n  x: git+ssh://git@git.example/x.git\n", true)]
    [InlineData("registries:\n  default: https://registry.example/\n", true)]
    [InlineData("registries:\n  default: https://user:pass@registry.example/\n", false)]
    [InlineData("registries: { default: HTTPS://token@registry.example/ }\n", false)]
    [InlineData("overrides:\n  x: git+ssh://git:pass@git.example/x.git\n", false)]
    [InlineData("'//registry.example/:_authToken': x\n", false)]
    [InlineData("'//registry.example/:_password': x\n", false)]
    [InlineData("tokenHelper: /bin/x\n", false)]
    public void TheWorkspaceOfPnpm_IsKeptAsAWhole_OrNotAtAll(string content, bool kept) => WhatIsKeptOf("pnpm-workspace.yaml", content).ShouldBe(kept ? content : null);

    [Theory]
    [InlineData("yarn-path \".yarn/releases/yarn-1.22.19.cjs\"", true)]
    [InlineData("network-timeout 600000", true)]
    [InlineData("--install.ignore-engines true", true)]
    [InlineData("registry \"https://registry.example/npm/\"", true)]
    [InlineData("\"@acme:registry\" \"https://registry.example/\"", true)]
    [InlineData("registry \"https://user:pass@registry.example/\"", false)]
    [InlineData("\"//registry.example/:_authToken\" \"x\"", false)]
    [InlineData("_auth x", false)]
    [InlineData("username someone", false)]
    [InlineData("lastUpdateCheck 1500000000000", false)]
    public void ALineOfYarnrc_IsKeptOnlyWhenItHoldsNoLogin(string line, bool kept) => WhatIsKeptOf(".yarnrc", line).ShouldBe(kept ? line + "\n" : null);

    [Theory]
    [InlineData("nodeLinker: pnp\nyarnPath: .yarn/releases/yarn-4.5.0.cjs\nnpmAuthToken: \"${NPM_TOKEN-}\"\nnpmScopes: { a: { npmAuthIdent: '${B:-}' } }\n", true)]
    [InlineData("npmRegistryServer: https://registry.example\n", true)]
    [InlineData("npmRegistryServer: https://user:pass@registry.example\n", false)]
    [InlineData("npmAuthToken: x\n", false)]
    [InlineData("npmAuthToken:\n  x\n", false)]
    [InlineData("npmAuthToken: \"${NPM_TOKEN-npm_x}\"\n", false)]
    [InlineData("npmAuthToken: \"${NPM_TOKEN-}\"\nnpmScopes: { a: { \"npmAuthIdent\": \"x:y\" } }\n", false)]
    public void TheSettingsOfYarn_AreKeptAsAWhole_OrNotAtAll(string content, bool kept) => WhatIsKeptOf(".yarnrc.yml", content).ShouldBe(kept ? content : null);

    [Theory]
    [InlineData(".yarnrc")]
    [InlineData(".yarnrc.yml")]
    [InlineData("pnpm-workspace.yaml")]
    [InlineData(".env")]
    [InlineData(".npmrc")]
    [InlineData("bunfig.toml")]
    [InlineData(".dockerignore")]
    public void ALink_IsLeftOut_AndWhatItPointsAtStaysAsItIs(string name)
    {
        const string content = "VITE_A=1\nengine-strict=true\n";
        var project = Path.Combine(_folder, "project");

        Write("outside.txt", content);
        Directory.CreateDirectory(project);
        File.CreateSymbolicLink(Path.Combine(project, name), Path.Combine(_folder, "outside.txt"));

        Functions(new BuildChoices(), $"BUILD_DIR='{project}'; keep_only_what_may_be_built").ExitCode.ShouldBe(0);

        Directory.GetFiles(project).Select(Path.GetFileName).ShouldBe([".dockerignore"]);
        new FileInfo(Path.Combine(project, ".dockerignore")).LinkTarget.ShouldBeNull();
        File.ReadAllText(Path.Combine(_folder, "outside.txt")).ShouldBe(content);
    }

    [Fact]
    public void TheIgnoreFile_LetsBackInOnlyWhatWasWrittenAnew()
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".env.local"));
        WhatIsKeptOf(".env", "VITE_A=1");

        File.ReadAllLines(Path.Combine(_folder, ".dockerignore")).ShouldBe(["**/.git", "**/node_modules", "**/.env*", "**/.npmrc", "**/bunfig.toml", "**/pnpm-workspace.yaml", "**/.yarnrc*", "!.env"]);
    }

    [Fact]
    public void TheChecksum_ChangesWithAnythingThatIsBuilt_AndWithNothingElse()
    {
        Write("package.json", "{}");
        Write("src/a.js", "1");

        var before = Checksum();

        before.Length.ShouldBe(64);
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "src/a.js"), DateTime.UnixEpoch.AddYears(40));
        Write("node_modules/x/y.js", "1");
        Checksum().ShouldBe(before, "a time or an installed package is not part of it");

        var seen = new HashSet<string> { before };

        Write("src/a.js", "2");
        seen.Add(Checksum()).ShouldBeTrue("the content");
        File.Move(Path.Combine(_folder, "src/a.js"), Path.Combine(_folder, "src/b.js"));
        seen.Add(Checksum()).ShouldBeTrue("the name");
        File.SetUnixFileMode(Path.Combine(_folder, "src/b.js"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        seen.Add(Checksum()).ShouldBeTrue("whether it can be run");
        File.CreateSymbolicLink(Path.Combine(_folder, "link"), "src/b.js");
        seen.Add(Checksum()).ShouldBeTrue("a link");
        seen.Add(Checksum(new BuildChoices { Node = NodeRelease.Node22 })).ShouldBeTrue("the Dockerfile");
        seen.Add(Checksum(version: "2.0.0")).ShouldBeTrue("the version");
    }

    [Theory]
    [InlineData(1, "x\\nERROR: failed to solve: process \"/bin/sh -c npm ci\" did not complete successfully: exit code: 137", "server_too_small", "memory")]
    [InlineData(102, "x\\nERROR: failed to solve: ResourceExhausted: process \"/bin/sh -c npm ci\" did not complete successfully: cannot allocate memory", "server_too_small", "memory")]
    [InlineData(1, "x\\nexecutor failed running [/bin/sh -c npm ci]: exit code: 137", "server_too_small", "memory")]
    [InlineData(137, "x\\nThe command returned a non-zero code: 137", "server_too_small", "memory")]
    [InlineData(1, "exit code: 137\\nERROR: failed to solve: process \"/bin/sh -c npm ci\" did not complete successfully: exit code: 1", "build_failed", "")]
    [InlineData(134, "Aborted\\nThe command returned a non-zero code: 134", "build_failed", "")]
    public void AFailedBuild_IsUnderstoodByDockersOwnLastLine(int status, string output, string code, string detail)
    {
        Functions(new BuildChoices(), $"report() {{ printf 'REASON %s/%s\\n' \"$3\" \"$5\"; }}; explain_failed_build {status} $'{output}'").Output.ShouldContain($"REASON {code}/{detail}\n".Replace("\n", Environment.NewLine));
    }

    // Removing an image can leave the one below it without a name; a removal can also be refused, and that must not be asked for ever.
    [Theory]
    [InlineData("new", "older=below below=lowest lowest=", "new")]
    [InlineData("new", "older=", "new")]
    [InlineData("new", "", "new")]
    [InlineData("new used", "older=below below=", "new used")]
    public void OnlyTheNewestLeftover_Stays(string staying, string below, string left)
    {
        var docker = "docker() { case \"$1\" in images) cat \"$LIST\" ;; rmi) grep -q \"^$2$\" \"$LIST\" && [ \"$2\" != used ] || return 1; next=; for pair in $BELOW; do [ \"${pair%%=*}\" = \"$2\" ] && next=\"${pair#*=}\"; done; "
            + "{ grep -v \"^$2$\" \"$LIST\"; [ -z \"$next\" ] || echo \"$next\"; } > \"$LIST.new\"; mv \"$LIST.new\" \"$LIST\" ;; esac; }";
        var first = below.Length == 0 ? "" : " older";

        var ended = Functions(new BuildChoices(), $"LIST=\"$(mktemp)\"; BELOW='{below}'; printf '%s\\n' {staying}{first} > \"$LIST\"; {docker}; remove_older_leftovers; echo LEFT $(cat \"$LIST\")");

        ended.Output.Split('\n').ShouldContain($"LEFT {left}", ended.Output);
    }

    // A docker command can be a wrapper around the real one; stopping only the wrapper would leave the build running.
    [Theory]
    [InlineData("sleep 300; echo")]
    [InlineData("trap '' TERM; sleep 300; echo")]
    public void StoppingTheBuild_StopsWhatItStartedToo(string wrapper)
    {
        var ended = Functions(new BuildChoices(), $"bash -c \"{wrapper}\" & WORK_PID=$!; sleep 1; pids=\"$(with_children \"$WORK_PID\")\"; echo \"STARTED $(echo $pids | wc -w | tr -d ' ')\"; stop_work; sleep 1; kill -0 $pids 2>/dev/null && echo 'STILL THERE'; echo END");

        ended.Output.ShouldSatisfyAllConditions(o => o.ShouldContain("STARTED 2"), o => o.ShouldContain("END"), o => o.ShouldNotContain("STILL THERE"));
    }

    [Fact]
    public void AFolderThatLeadsElsewhere_IsNeverTouched()
    {
        var elsewhere = Path.Combine(_folder, "elsewhere");

        Write("elsewhere/package.json", "{}");
        Write("elsewhere/.env", "SECRET=1");
        Directory.CreateDirectory(Path.Combine(_folder, "install"));
        Directory.CreateSymbolicLink(Path.Combine(_folder, "install", "app"), elsewhere);

        var ended = Functions(new BuildChoices(), $"INSTALL_DIR='{_folder}/install'; BUILD_SUB_PATH=app; open_build_folder; keep_only_what_may_be_built");

        ended.ExitCode.ShouldNotBe(0);
        File.ReadAllText(Path.Combine(elsewhere, ".env")).ShouldBe("SECRET=1");
    }

    private string WhatIsKeptOf(string file, string content)
    {
        Write(file, content);

        var ended = Functions(new BuildChoices(), $"BUILD_DIR='{_folder}'; keep_only_what_may_be_built");

        ended.ExitCode.ShouldBe(0, ended.Describe("cleaning the folder must work"));

        var path = Path.Combine(_folder, file);

        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    [Theory]
    [InlineData("requirements.txt", "--extra-index-url https://robot:private-1@pip.example/simple", true)]
    [InlineData("requirements.txt", "  -i 'https://private-1@pip.example/simple'", true)]
    [InlineData("requirements-dev", "--index-url=HTTPS://robot:private-1@pip.example/simple", true)]
    [InlineData("requirements.d/base.in", "shop @ git+https://private-1@git.example/shop.git", true)]
    [InlineData("requirements.txt", "https://robot:private-1@files.example/shop.whl", true)]
    [InlineData("requirements.txt", "shop @ https://robot:private-1@files.example/shop.whl", true)]
    [InlineData("requirements.txt", "flask\r\n--find-links https://robot:private-1@pip.example/\r\n", true)]
    [InlineData("pyproject.toml", "[tool.uv]\nextra-index-url = [\n  \"https://robot:private-1@pip.example/simple\",\n]", true)]
    [InlineData("pyproject.toml", "[[tool.poetry.source]]\nurl = 'https://robot:private-1@pip.example/simple'", true)]
    [InlineData("uv.lock", "source = { registry = \"https://robot:private-1@pip.example/simple\" }", true)]
    [InlineData("poetry.lock", "url = \"https://private-1@git.example/shop.git\"", true)]
    [InlineData("requirements.txt", "# --index-url https://robot:private-1@pip.example/simple", false)]
    [InlineData("requirements.txt", "# shop @ git+https://private-1@git.example/shop.git", false)]
    [InlineData("requirements.txt", "--index-url https://pip.example/simple\nshop @ git+https://git@git.example/shop.git\na@b.example", false)]
    [InlineData("requirements.txt", "--index-url https://pip.example/simple/@acme/", false)]
    [InlineData("pyproject.toml", "authors = [{ email = \"a@b.example\" }]\nhomepage = \"https://b.example/@a\"", false)]
    [InlineData("nuget.config", "<packageSourceCredentials><acme><add key=\"Username\" value=\"x\" /><add key=\"ClearTextPassword\" value=\"private-1\" /></acme></packageSourceCredentials>", true)]
    [InlineData("NuGet.Config", "<add key='Password'\r\n     value='private-1' />", true)]
    [InlineData("src/nuget.config", "<add value=\"private-1\" key=\"ClearTextPassword\" />", true)]
    [InlineData("nuget.config", "<add key=\"a\" value=\"https://private-1@nuget.example/v3\" />", true)]
    [InlineData("nuget.config", "<add key=\"ClearTextPassword\" value=\"%private-1\" />", true)]
    [InlineData("nuget.config", "<add key=\"ClearTextPassword\" value=\"%TOKEN%\" /><add key=\"Username\" value=\"private-1\" />", false)]
    [InlineData("nuget.config", "<add key=\"ClearTextPassword\" value=\"\" /><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" />", false)]
    [InlineData("Shop.csproj", "<RestoreSources>https://robot:private-1@nuget.example/v3</RestoreSources>", true)]
    [InlineData("Shop.csproj", "<RepositoryUrl>https://acme@dev.azure.example/acme/_git/shop</RepositoryUrl>", false)]
    [InlineData("nuget.config", "LONG<add key=\"ClearTextPassword\" value=\"private-1\" />\n", true)]
    [InlineData("Shop.csproj", "LONG<RestoreSources>https://robot:private-1@nuget.example/v3</RestoreSources>\n", true)]
    [InlineData("requirements.txt", "LONG--index-url https://robot:private-1@pip.example/simple\n", true)]
    [InlineData("README.md", "pip install --index-url https://robot:private-1@pip.example/simple", false)]
    [InlineData(".venv/requirements.txt", "--index-url https://robot:private-1@pip.example/simple", false)]
    public void ALoginForPackages_StopsTheBuild_AndIsNotSaid(string file, string content, bool stops)
    {
        Write(file, content.StartsWith("LONG", StringComparison.Ordinal) ? string.Concat(Enumerable.Repeat(content[4..], 20_000)) : content);

        var ended = Functions(PythonBuild.DraftOf(new PythonBuildChoices(), "requirements.txt"), $"BUILD_DIR='{_folder}'; refuse_logins_of_packages; echo GOES ON");

        ended.Output.ShouldNotContain("private-1");
        ended.Output.Contains($"{file} holds a login for packages").ShouldBe(stops, ended.Describe("only a login stops the build"));
        ended.Output.Contains("GOES ON").ShouldBe(!stops);
        Functions(new BuildChoices(), $"BUILD_DIR='{_folder}'; refuse_logins_of_packages; echo GOES ON").Output.ShouldContain("GOES ON", customMessage: "a Node project is not searched");
    }

    [Fact]
    public void AFileWithAStrangeName_IsNotNamed()
    {
        Write("a\nb;$(id).txt", "--index-url https://robot:private-1@pip.example/simple");

        var ended = Functions(PythonBuild.DraftOf(new PythonBuildChoices(), "requirements.txt"), $"BUILD_DIR='{_folder}'; refuse_logins_of_packages");

        ended.Output.ShouldContain("A list of packages holds a login");
        ended.Output.ShouldNotContain("$(id)");
    }

    [Fact]
    public void WhatHoldsLoginsOfPython_IsLeftOutToo()
    {
        Write("requirements.txt", "");
        Functions(PythonBuild.DraftOf(new PythonBuildChoices(), "requirements.txt"), $"BUILD_DIR='{_folder}'; keep_only_what_may_be_built").ExitCode.ShouldBe(0);

        File.ReadAllLines(Path.Combine(_folder, ".dockerignore")).ShouldBe(["**/.git", "**/node_modules", "**/.env*", "**/.npmrc", "**/bunfig.toml", "**/pnpm-workspace.yaml", "**/.yarnrc*", "**/.venv", "**/venv", "**/__pycache__", "**/pip.conf", "**/pip.ini", "**/poetry.toml", "**/.netrc", "**/.pypirc"]);
    }

    [Theory]
    [InlineData("web: python serve.py --port $PORT", "RAN [serve.py --port 3000]")]
    [InlineData("release: python no.py\r\nweb:python 'a b.py'\r\n", "RAN [a b.py]")]
    [InlineData(" web : python one.py\nweb: python two.py", "RAN [one.py]")]
    [InlineData("web: X=\"it's $PORT\" python x.py", "RAN [x.py]")]
    [InlineData("worker: python x.py", "The Procfile has no line")]
    [InlineData("web:", "The Procfile has no line")]
    public void AProcfile_StartsItsWebLine(string procfile, string said)
    {
        Write("Procfile", procfile);

        var output = Started(PythonStart.Procfile);

        output.ShouldContain(said);
        output.Split("RAN").Length.ShouldBeLessThanOrEqualTo(2, "one line starts the app");
    }

    [Theory]
    [InlineData("shop/wsgi.py", "", "RAN [--bind 0.0.0.0:3000 --threads 8 shop.wsgi]", false)]
    [InlineData("shop/wsgi.py", "STATIC_ROOT = BASE / 'x'", "RAN [--bind 0.0.0.0:3000 --threads 8 shop.wsgi]", true)]
    [InlineData("shop/wsgi.py", "# STATIC_ROOT = 'x'", "shop.wsgi", false)]
    [InlineData("shop/wsgi.py other/wsgi.py", "", "not found in exactly one folder", false)]
    [InlineData("shop/x.py", "", "not found in exactly one folder", false)]
    public void Django_CollectsItsFiles_OnlyWhereTheyHaveAPlace(string files, string settings, string said, bool collects)
    {
        foreach (var file in files.Split(' ')) Write(file, "");
        Write("conf/deep/base.py", settings);

        var output = Started(PythonStart.Django);

        output.ShouldContain(said);
        output.Contains("RAN [manage.py collectstatic --noinput]").ShouldBe(collects);
    }

    [Fact]
    public void Django_DoesNotStart_WhenItsFilesAreNotCollected()
    {
        Write("shop/wsgi.py", "");
        Write("shop/settings.py", "STATIC_ROOT = 'x'");

        var output = Started(PythonStart.Django, "exit 1");

        output.ShouldContain("'manage.py collectstatic' failed, so the app was not started");
        output.ShouldNotContain("shop.wsgi");
    }

    // The build and the start of the image, run by this computer's own .NET instead of the one in the image: everything else is what a server runs.
    [Fact]
    public async Task ADotNetSolution_IsPublishedAndStarted_WhateverItsFilesAreCalled()
    {
        const string web = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks><AssemblyName>the shop</AssemblyName><RuntimeIdentifier>win-x64</RuntimeIdentifier><SelfContained>true</SelfContained><PublishSingleFile>true</PublishSingleFile><PublishAot>true</PublishAot></PropertyGroup><ItemGroup><ProjectReference Include=\"../Tool/Tool.csproj\" /></ItemGroup></Project>";

        Write("project/global.json", "{ \"sdk\": { \"version\": \"9.0.1\", \"rollForward\": \"disable\" } }");
        Write("project/src/My $(id) Shop/My 'Shop'.csproj", web);
        Write("project/src/My $(id) Shop/Program.cs", "var app = Microsoft.AspNetCore.Builder.WebApplication.CreateSlimBuilder(args).Build(); Microsoft.AspNetCore.Builder.EndpointRouteBuilderExtensions.MapGet(app, \"/\", () => Tool.Name + System.Environment.Version.Major); app.Run();");
        Write("project/src/Tool/Tool.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        Write("project/src/Tool/Tool.cs", "public static class Tool { public static string Name = \"net \"; public static void Main() { } }");
        Write("project/tests/Tests.csproj", web.Replace("<PropertyGroup>", "<PropertyGroup><IsTestProject>true</IsTestProject>"));

        var (build, start) = ScriptsOfDotNet();
        var built = Run("/bin/bash", ["-c", build], null, TimeSpan.FromMinutes(5));

        built.ExitCode.ShouldBe(0, built.Describe("the solution must be published"));

        var port = FreePort();

        using var app = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/bash", ["-c", start]) { WorkingDirectory = Path.Combine(_folder, "out"), Environment = { ["PORT"] = $"{port}", ["ASPNETCORE_HTTP_PORTS"] = "" } })!;

        try
        {
            (await AnswerAsync($"http://127.0.0.1:{port}/")).ShouldBe("net 9");
        }
        finally
        {
            app.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData("a/A.csproj b/B.csproj", "has 2 web projects")]
    [InlineData("node_modules/x/A.csproj", "has 0 web projects")]
    public void WithoutExactlyOneWebProject_NothingIsBuilt(string files, string said)
    {
        foreach (var file in files.Split(' ')) Write("project/" + file, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");

        var built = Run("/bin/bash", ["-c", ScriptsOfDotNet().Build], null, TimeSpan.FromMinutes(1));

        built.ExitCode.ShouldBe(1);
        built.Output.ShouldContain(said);
    }

    private (string Build, string Start) ScriptsOfDotNet()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "project"));

        var lines = DotNetDockerfile.Write(new DotNetBuildChoices { Target = DotNetRelease.DotNet9, Sdk = DotNetRelease.DotNet9 }).Split('\n');
        var (build, start) = (ScriptIn(lines.Single(l => l.StartsWith("RUN [", StringComparison.Ordinal))), ScriptIn(lines.Single(l => l.StartsWith("CMD ", StringComparison.Ordinal))));

        return (build.Replace("find /src ", $"find '{_folder}/project' ").Replace("-o /app ", $"-o '{_folder}/out' ").Replace("> /app/", $"> '{_folder}/out/'"), start);
    }

    private static string ScriptIn(string line) => System.Text.Json.JsonSerializer.Deserialize<string[]>(line[line.IndexOf('[')..])[2];

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);

        listener.Start();

        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<string> AnswerAsync(string address)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var until = DateTime.UtcNow.AddSeconds(30);

        while (true)
        {
            try
            {
                return await http.GetStringAsync(address);
            }
            catch (HttpRequestException) when (DateTime.UtcNow < until)
            {
                await Task.Delay(200);
            }
        }
    }

    // The start command of the image in the project's folder, with stand-ins that tell what they were started with.
    private string Started(PythonStart start, string pythonEnds = "")
    {
        foreach (var name in new[] { "python", "gunicorn" }) Write("bin/" + name, $"#!/bin/bash\necho \"RAN [$*]\"\n{(name == "python" ? pythonEnds : "")}\n");

        var command = System.Text.Json.JsonSerializer.Deserialize<string[]>(PythonDockerfile.Write(new PythonBuildChoices { Start = start }).TrimEnd('\n').Split('\n')[^1]["CMD ".Length..]);

        return Run("/bin/bash", ["-c", $"cd '{_folder}' && chmod +x bin/* && export PORT=3000 PATH=\"$PWD/bin:$PATH\" && exec {command[0]} -c \"$1\"", "-", command[2]], null, TimeSpan.FromSeconds(30)).Output.Replace("\r\n", "\n");
    }

    // What a person is asked about is found by Squid, and what reaches the build is chosen by the script. A line only the script lets through would be public without anybody having been asked.
    [Fact]
    public void WhatTheScriptLetsThrough_IsWhatSquidLooksAt()
    {
        const string text = "VITE_A=1\r\nexport  VITE_B = 2\n\tPUBLIC_C=\"x\"\n\vVITE_D=4\n\fVITE_E=5\nexport\tVITE_F=6\n# VITE_G=7\nvite_h=8\nVITE_=9\nVITE_I-J=10\nSECRET=x\rVITE_K=11\nSECRET=y\0VITE_L=12\nVITE_M:13\nexportVITE_N=14\n\u00a0VITE_O=15\nVITE_P=a=b # c\nX=\"\nVITE_Q=17\n\"\nexport export VITE_R=18\n VITE_S =é\nEXPO_PUBLIC_T=20\nNEXT_PUBLIC_U";

        foreach (var file in PublicValues.Files) Write(file, text);

        Functions(new BuildChoices(), $"BUILD_DIR='{_folder}'; keep_only_what_may_be_built").ExitCode.ShouldBe(0);

        var found = PublicValues.Read(".env", text).Select(v => v.Name).ToList();

        found.Count.ShouldBe(12);

        foreach (var file in PublicValues.Files)
            File.ReadAllLines(Path.Combine(_folder, file)).Select(l => l.Split('=')[0].Replace("export", "").Trim()).ShouldBe(found, $"{file} holds other lines than the ones Squid judged");
    }

    private string Checksum(BuildChoices choices = null, string version = "1.0.0") => Functions(choices ?? new BuildChoices(), $"BUILD_DIR='{_folder}'; RELEASE_VERSION='{version}'; printf 'SUM %s\\n' \"$(build_checksum)\"").Output.Split('\n').Single(l => l.StartsWith("SUM ", StringComparison.Ordinal))[4..].Trim();

    private void Write(string path, string content)
    {
        var full = Path.Combine(_folder, path);

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    // The real script up to where it begins to act, with a stand-in for each value of a deployment, and then the call under test.
    private static ScriptRun Functions(BuildChoices choices, string call) => Functions(NodeBuild.DraftOf(choices), call);

    private static ScriptRun Functions(BuildDraft draft, string call)
    {
        var plan = BuildPlan.Render(new RecipeRenderContext { PackageId = "app", Facts = new PackageFacts(), TargetRoles = ["web"] }, draft);
        var script = plan.Steps[1].Actions[0].Properties["Squid.Action.Script.ScriptBody"];
        var begins = script.LastIndexOf("\nrequire_docker\n", StringComparison.Ordinal);

        begins.ShouldBeGreaterThan(0, "the script no longer begins to act with require_docker");

        var functions = System.Text.RegularExpressions.Regex.Replace(script[..begins], "'#\\{if [^']*'", "''");

        functions = System.Text.RegularExpressions.Regex.Replace(functions, "'#\\{[^']*'", "'ODA4MA=='");

        return Run("/bin/bash", ["-c", functions + "\n" + call], null, TimeSpan.FromSeconds(30));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
