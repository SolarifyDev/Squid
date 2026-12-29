using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. The real recipe reads small Python projects, and its real script builds and runs them on a real Docker host with packages from the real index.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed class PublishRecipePythonDockerE2ETests : PublishRecipeDockerTest
{
    private const string Flask = "import os\nfrom flask import Flask\n\napp = Flask(__name__)\n\n@app.get('/')\ndef home():\n    return f\"flask {os.getuid()} {os.environ.get('AT_RUN', '')}\"\n";
    private const string FastApi = "import os\nfrom fastapi import FastAPI\n\napp = FastAPI()\n\n@app.get('/')\ndef home():\n    return f'fastapi {os.getuid()}'\n";
    private const string Project = "[project]\nname = \"shop\"\nversion = \"1.0.0\"\nrequires-python = \">=3.11\"\ndependencies = [\"fastapi>=0.110\"]\n";
    private const string Poetry = "[tool.poetry]\nname = \"shop\"\nversion = \"1.0.0\"\ndescription = \"\"\nauthors = []\npackage-mode = false\n\n[tool.poetry.dependencies]\npython = \"^3.11\"\nflask = \"^3.0\"\n";

    public static TheoryData<string, string> Projects() => new()
    {
        { "pip and Flask", "flask 1000" },
        { "uv and FastAPI", "fastapi 1000" },
        { "Poetry and Flask in src", "flask 1000" },
        { "a Procfile", "procfile 1000" }
    };

    [Theory]
    [MemberData(nameof(Projects))]
    public async Task AProject_IsBuiltAndAnswers_AsAnOrdinaryUser(string project, string answer)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]), FilesOf(project));

        ended.ExitCode.ShouldBe(0, ended.Describe($"{project} must be built and answer"));
        (await app.GetAsync("/")).ShouldContain(answer);
        InTheApp(app, "ls", "-A", "/root").ShouldNotContain(".cache");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Django_AnswersWithItsCollectedFiles_AndSaysWhyItCannot(bool canCollect)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var settings = "SECRET_KEY = 'x'\nALLOWED_HOSTS = ['*']\nROOT_URLCONF = 'shop.urls'\nINSTALLED_APPS = ['django.contrib.staticfiles']\nSTATIC_URL = 'static/'\nSTATICFILES_DIRS = ['assets']\n" + (canCollect ? "STATIC_ROOT = '/app/collected'\n" : "STATIC_ROOT = None\n");
        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]),
        [
            ("requirements.txt", "django>=5,<6\n"), ("assets/a.css", "body{}"), ("shop/__init__.py", ""), ("shop/settings.py", settings),
            ("manage.py", "import os, sys\nfrom django.core.management import execute_from_command_line\nos.environ['DJANGO_SETTINGS_MODULE'] = 'shop.settings'\nexecute_from_command_line(sys.argv)\n"),
            ("shop/wsgi.py", "import os\nfrom django.core.wsgi import get_wsgi_application\nos.environ['DJANGO_SETTINGS_MODULE'] = 'shop.settings'\napplication = get_wsgi_application()\n"),
            ("shop/urls.py", "import os\nfrom django.http import HttpResponse\nfrom django.urls import path\nurlpatterns = [path('', lambda r: HttpResponse(open('/app/collected/a.css').read()))]\n")
        ]);

        (ended.ExitCode == 0).ShouldBe(canCollect, ended.Describe("Django starts only with its files collected"));

        if (canCollect) (await app.GetAsync("/")).ShouldBe("body{}");
        else ended.Output.ShouldContain("'manage.py collectstatic' failed, so the app was not started");
    }

    [Fact]
    public async Task TheNextVersion_TakesTheOthersPlace()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        (await app.DeployAsync(new BuildRecipe([new PythonBuild()]), FilesOf("pip and Flask"))).ExitCode.ShouldBe(0);

        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]), [("requirements.txt", "flask\n"), ("app.py", Flask.Replace("flask {", "second {"))], version: "1.0.1");

        ended.ExitCode.ShouldBe(0, ended.Describe("the next version must be built"));
        (await app.GetAsync("/")).ShouldContain("second 1000");
    }

    [Theory]
    [InlineData("pip and Flask")]
    [InlineData("uv and FastAPI")]
    [InlineData("a Procfile")]
    public async Task AnApp_StopsWhenItIsAskedTo(string project)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]), FilesOf(project));

        ended.ExitCode.ShouldBe(0, ended.Describe("it must be built and answer"));

        var watch = System.Diagnostics.Stopwatch.StartNew();

        Run("docker", ["stop", app.ContainerName], null, TimeSpan.FromSeconds(30));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(8), "Docker kills an app that has not ended after 10 seconds");
    }

    // Settings are left out and the app is built without them; a list of packages cannot be, so it stops the build.
    [Fact]
    public async Task ALoginInASettingsFile_IsNeitherInTheImageNorInWhatIsSaid()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        const string pip = "[global]\nextra-index-url = https://robot:private-1@pip.example/simple\n";
        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]),
            [.. FilesOf("pip and Flask"), ("pip.conf", pip), (".venv/pip.conf", pip), ("poetry.toml", "[http-basic.a]\npassword = \"private-2\"\n"), (".netrc", "machine pip.example login a password private-3\n"), ("tools/.pypirc", "password = private-4\n"), (".env", "TOKEN=private-5\n")]);

        ended.ExitCode.ShouldBe(0, ended.Describe("it must be built without these files"));
        ended.Output.ShouldNotContain("private-");
        app.ImageHistory().ShouldNotContain("private-");
        InTheApp(app, "grep", "-rl", "private-", "/app", "/home", "/tmp").Trim().ShouldBeEmpty();
    }

    [Fact]
    public async Task ALoginInAListOfPackages_StopsBeforeAnythingIsBuilt()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        var ended = await app.DeployAsync(new BuildRecipe([new PythonBuild()]), [.. FilesOf("pip and Flask"), ("more/base.txt", "--extra-index-url https://robot:private-1@pip.example/simple\n")]);

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("more/base.txt holds a login for packages");
        ended.Output.ShouldNotContain("private-1");
        Run("docker", ["images", "-q", "--filter", $"label=squid.app={app.ContainerName}"], null, TimeSpan.FromSeconds(30)).Output.Trim().ShouldBeEmpty();
    }

    private static (string, string)[] FilesOf(string project) => project switch
    {
        "pip and Flask" => [("requirements.txt", "flask\n"), ("app.py", Flask)],
        "uv and FastAPI" => [("pyproject.toml", Project), ("app/__init__.py", ""), ("app/main.py", FastApi)],
        "Poetry and Flask in src" => [("pyproject.toml", Poetry), ("src/main.py", Flask)],
        "a Procfile" => [("requirements.txt", "flask\n"), ("Procfile", "web: python serve.py \"$PORT\"\n"), ("serve.py", "import os, sys\nfrom flask import Flask\napp = Flask(__name__)\napp.add_url_rule('/', view_func=lambda: f'procfile {os.getuid()}')\napp.run('0.0.0.0', int(sys.argv[1]))\n")],
        _ => throw new ArgumentOutOfRangeException(nameof(project), project, "no such project")
    };

    private static string InTheApp(PublishedApp app, params string[] command) => Run("docker", ["exec", app.ContainerName, .. command], null, TimeSpan.FromSeconds(60)).Output;
}
