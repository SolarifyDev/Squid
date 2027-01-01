using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Python;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class PythonBuildTests
{
    private const string FastApi = "main.py=from fastapi import FastAPI\n~app = FastAPI()";
    private const string Flask = "app.py=app = Flask(__name__)";

    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "BuildDockerfiles");

    public static readonly Dictionary<string, PythonBuildChoices> Recorded = new()
    {
        ["python-pip-procfile"] = new PythonBuildChoices { HasLockFile = true, Start = PythonStart.Procfile },
        ["python-pip-django"] = new PythonBuildChoices { HasLockFile = true, Start = PythonStart.Django },
        ["python-uv-fastapi"] = new PythonBuildChoices { Python = PythonRelease.Python313, Installer = PythonInstaller.Uv, HasLockFile = true, Start = PythonStart.FastApi, File = PythonAppFile.AppMain },
        ["python-poetry-flask"] = new PythonBuildChoices { Installer = PythonInstaller.Poetry, HasLockFile = true, Start = PythonStart.Flask, File = PythonAppFile.SrcApp, Name = PythonAppName.Server },
        ["python-uv-without-lock-streamlit"] = new PythonBuildChoices { Installer = PythonInstaller.Uv, Start = PythonStart.Streamlit, File = PythonAppFile.StreamlitApp }
    };

    public static TheoryData<string> Names() => new(Recorded.Keys);

    // ── Which version ───

    [Theory]
    [InlineData(null, 12, true)]
    [InlineData("3", 12, true)]
    [InlineData("3.13", 13, true)]
    [InlineData("3.11.4", 11, true)]
    [InlineData(">=3.10", 12, true)]
    [InlineData(">=3.13", 13, true)]
    [InlineData(">=3.9,<3.12", 11, true)]
    [InlineData(">=3.9, <4", 12, true)]
    [InlineData("<4.0,>=3.14", 14, true)]
    [InlineData("<=3.12", 11, true)]
    [InlineData("==3.13.*", 13, true)]
    [InlineData("~=3.13", 13, true)]
    [InlineData("~=3.11.2", 11, true)]
    [InlineData("^3.11", 12, true)]
    [InlineData("~3.11", 11, true)]
    [InlineData(">=3.10,!=3.12.1", 12, true)]
    [InlineData("^3.8 || ^3.13", 12, true)]
    [InlineData("3.9.18", 11, false)]
    [InlineData("2.7", 11, false)]
    [InlineData(">=3.15", 14, false)]
    [InlineData(">=4", 14, false)]
    [InlineData("banana", 12, false)]
    [InlineData(">=3.13,<3.12", 12, false)]
    [InlineData(">=3.999", 14, false)]
    public void TheVersion_IsTheDefaultWhereItFits_ElseTheNearest(string asked, int minor, bool fits) => PythonVersionChoice.For(asked).ShouldBe(((PythonRelease)minor, fits));

    [Theory]
    [InlineData(null, "3.13", 13)]
    [InlineData(">=3.10", "3.13", 13)]
    [InlineData("<3.13", "3.13", 12)]
    [InlineData(null, "3.10", 12)]
    public void AnApp_KeepsItsVersion_WhereTheProjectAllowsIt(string asked, string before, int minor) => ((int)PythonVersionChoice.For(asked, before).Release).ShouldBe(minor);

    // ── What a project says ───

    [Theory]
    [InlineData("requirements.txt=flask\n" + Flask, "pip requirements.txt")]
    [InlineData("requirements.txt=flask\npyproject.toml=[tool.ruff]\n" + Flask, "pip requirements.txt")]
    [InlineData("requirements.txt=flask\npyproject.toml=[project]\nuv.lock=\n" + Flask, "uv uv.lock")]
    [InlineData("requirements.txt=flask\nuv.lock=\n" + Flask, "pip requirements.txt")]
    [InlineData("pyproject.toml=[tool.poetry]\npoetry.lock=\n" + Flask, "poetry poetry.lock")]
    [InlineData("pyproject.toml=[tool.poetry.dependencies]\n" + Flask, "poetry pyproject.toml")]
    [InlineData("pyproject.toml=[project]\n" + Flask, "uv pyproject.toml")]
    [InlineData("pyproject.toml=[tool.ruff]\n" + Flask, "none ")]
    [InlineData("pyproject.toml=[project]\npdm.lock=", "pdm pdm.lock")]
    [InlineData("Pipfile=[packages]", "pipenv Pipfile")]
    [InlineData("main.py=print(1)", " ")]
    public async Task WhatInstallsThePackages_IsTold(string files, string installer)
    {
        var facts = await FactsOf(files);

        $"{facts.Values.GetValueOrDefault(PackageFactKeys.PythonInstaller)} {facts.Values.GetValueOrDefault(PackageFactKeys.PythonInstallerFile)}".ShouldBe(installer);
    }

    [Theory]
    [InlineData("main.py=app = FastAPI()", "fastapi main.py app")]
    [InlineData("app/__init__.py=application: Flask = flask.Flask(__name__)", "flask app/__init__.py application")]
    [InlineData("src/app.py=api = fastapi.FastAPI(title='x')", "fastapi src/app.py api")]
    [InlineData("main.py=app = FastAPI()\nProcfile=web: python main.py", "procfile")]
    [InlineData("main.py=app = FastAPI()\nProcfile=worker: python main.py", "fastapi main.py app")]
    [InlineData("main.py=app = FastAPI()\napp.py=app = Flask(__name__)", "")]
    [InlineData("main.py=  app = FastAPI()", "")]
    [InlineData("main.py=# app = FastAPI()", "")]
    [InlineData("main.py=shop = FastAPI()", "")]
    [InlineData("shop.py=app = FastAPI()", "")]
    [InlineData("main.py=import streamlit as st", "streamlit main.py")]
    [InlineData("main.py=import streamlit\nstreamlit_app.py=from streamlit import title", "streamlit streamlit_app.py")]
    [InlineData("main.py=import streamlit\napp.py=import streamlit", "")]
    [InlineData("main.py=import streamlit_extras", "")]
    public async Task HowTheAppStarts_IsTold_OnlyWhenThereIsOneAnswer(string files, string start)
    {
        var facts = await FactsOf("requirements.txt=x\n" + files);

        string.Join(' ', new[] { PackageFactKeys.PythonStart, PackageFactKeys.PythonStartFile, PackageFactKeys.PythonStartName }.Select(k => facts.Values.GetValueOrDefault(k)).Where(v => v != null)).ShouldBe(start);
    }

    [Theory]
    [InlineData("requirements.txt=Django==5.2\nmanage.py=\nshop/wsgi.py=", "django", "gunicorn 27.0.1")]
    [InlineData("requirements.txt=django\n~gunicorn>=20\nmanage.py=\nshop/wsgi.py=", "django", null)]
    [InlineData("requirements.txt=django\nmanage.py=\nshop/wsgi.py=\nother/wsgi.py=", null, null)]
    [InlineData("requirements.txt=django\nmanage.py=\nshop/asgi.py=", null, null)]
    [InlineData("requirements.txt=django\nmanage.py=\na b/wsgi.py=", null, null)]
    [InlineData("requirements.txt=fastapi\n" + FastApi, "fastapi", "uvicorn 0.58.0")]
    [InlineData("requirements.txt=fastapi[standard]\n" + FastApi, "fastapi", null)]
    [InlineData("requirements.txt=flask\n" + Flask, "flask", "gunicorn 27.0.1")]
    [InlineData("requirements.txt=flask\nProcfile=web: python app.py", "procfile", null)]
    public async Task AServerSquidAdds_IsShown(string files, string start, string added)
    {
        var facts = await FactsOf(files);
        var draft = new PythonBuild().Read(facts);

        facts.Values.GetValueOrDefault(PackageFactKeys.PythonStart).ShouldBe(start);
        draft.Shown.FirstOrDefault(c => c.Name == BuildChoiceNames.AddedServer)?.Value.ShouldBe(added);
        (draft.Problem == null).ShouldBe(start != null);
    }

    [Theory]
    [InlineData("requirements.txt=fastapi\n" + FastApi + "\n.python-version=3.13", "3.13", null, ".python-version")]
    [InlineData("requirements.txt=fastapi\n" + FastApi + "\nruntime.txt=python-3.9.1", "3.11", "3.9.1", "runtime.txt")]
    [InlineData("pyproject.toml=[tool.poetry.dependencies]~python = \"^3.13\"\npoetry.lock=\n" + FastApi, "3.13", null, "pyproject.toml")]
    [InlineData("requirements.txt=fastapi\n" + FastApi, "3.12", null, null)]
    public async Task ThePreview_SaysWhichVersion_AndWhy(string files, string version, string asked, string source)
    {
        var shown = new PythonBuild().Read(await FactsOf(files)).Shown.Single(c => c.Name == BuildChoiceNames.Python);

        (shown.Value, shown.Asked, shown.Source?.File).ShouldBe((version, asked, source));
    }

    // ── What is refused ───

    [Theory]
    [InlineData("requirements.txt=requests\nmain.py=print(1)", "'web: python main.py'")]
    [InlineData("requirements.txt=flask\nshop.py=app = Flask(__name__)", "'web: gunicorn main:app'")]
    [InlineData("requirements.txt=django", "'web: gunicorn mysite.wsgi'")]
    [InlineData("requirements.txt=fastapi", "'web: uvicorn main:app --host 0.0.0.0 --port $PORT'")]
    [InlineData("pyproject.toml=[project]\npdm.lock=\n" + Flask, "pdm export -o requirements.txt")]
    [InlineData("Pipfile=[packages]\n" + Flask, "pipenv requirements > requirements.txt")]
    [InlineData("requirements.txt=flask\n" + Flask + "\npackage.json={ \"scripts\": { \"build\": \"x\" } }", "one language at a time")]
    [InlineData("requirements.txt=x\nGemfile=gem 'rails'\nProcfile=web: x", "runs with rails (Gemfile)")]
    [InlineData("requirements.txt=--index-url https://pip.acme.example/simple\n~flask\n" + Flask, "takes packages from 'pip.acme.example'")]
    public async Task WhatCannotBeBuilt_IsRefusedWithTheNextStep(string files, string reason) => new PythonBuild().Read(await FactsOf(files)).Problem.ShouldNotBeNull().ShouldContain(reason);

    [Theory]
    [InlineData("requirements.txt=flask\n" + Flask + "\npackage.json={ \"devDependencies\": { \"prettier\": \"3\" } }", "Python")]
    [InlineData("requirements.txt=flask\n" + Flask + "\npackage.json={ \"scripts\": { \"start\": \"x\" }, \"dependencies\": { \"express\": \"5\" } }", "Node")]
    [InlineData("requirements.txt=black\npackage.json={ \"scripts\": { \"start\": \"x\" } }", "Node")]
    [InlineData("requirements.txt=black\nProcfile=web: python x.py", "Python")]
    public async Task AProjectWithTwoLanguages_BelongsToTheOneOfItsFirstFramework(string files, string language)
    {
        var match = new Squid.Core.Services.Publishing.Recipes.Build.BuildRecipe([new NodeBuild(), new PythonBuild(), new DotNetBuild()]).Match(await FactsOf(files));

        match.Reasons.Single().ShouldBe($"The package is a {language} project without a Dockerfile, which Squid can build");
    }

    [Fact]
    public async Task AVersionUploadedBefore_IsAskedForAgain()
    {
        var facts = await FactsOf("requirements.txt=flask\n" + Flask);

        facts.Values.Remove(PackageFactKeys.PythonInstaller);

        new PythonBuild().Read(facts).Problem.ShouldContain("Upload it again");
    }

    // ── Logins ───

    [Theory]
    [InlineData("requirements.txt", "--extra-index-url https://robot:hunter2@pip.acme.example/simple", "pip.acme.example")]
    [InlineData("requirements.txt", "--index-url=https://robot:hunter2@pypi.org/simple", "pypi.org")]
    [InlineData("requirements.txt", "-i https://pypi.org/simple\n--extra-index-url https://download.pytorch.org/whl/cpu", "")]
    [InlineData("requirements.txt", "shop @ git+https://hunter2@git.acme.example/shop.git", "git.acme.example")]
    [InlineData("requirements.txt", "shop @ git+ssh://git@git.acme.example/shop.git", "git.acme.example")]
    [InlineData("requirements.txt", "shop @ git+https://github.com/acme/shop.git", "")]
    [InlineData("requirements.txt", "# https://robot:hunter2@pip.acme.example", "")]
    [InlineData("pyproject.toml", "[[tool.uv.index]]\nname = \"x\"\nurl = \"https://pip.acme.example/simple\"", "pip.acme.example")]
    [InlineData("pyproject.toml", "[[tool.poetry.source]]\nurl = 'https://robot:hunter2@pip.acme.example/simple'", "pip.acme.example")]
    [InlineData("pyproject.toml", "[tool.uv]\nextra-index-url = [\"https://a.example/x\", \"https://b.example/x\"]", "a.example b.example")]
    [InlineData("pyproject.toml", "[project.urls]\nurl = \"https://acme.example\"", "")]
    [InlineData("uv.toml", "index-url = \"https://pip.acme.example/simple\"", "pip.acme.example")]
    [InlineData("uv.toml", "[[index]]\nurl = \"https://pip.acme.example/simple\"", "pip.acme.example")]
    public async Task AnotherIndex_OrALogin_IsNamedByItsHostAlone(string file, string content, string hosts)
    {
        var facts = await Inspect.ZipAsync([(file, content), .. file == "uv.toml" ? new[] { ("pyproject.toml", "[project]") } : []]);

        string.Join(' ', (facts.Findings ?? []).Where(f => f.Key == PackageFindingKeys.PrivateRegistry && f.NeedsPerson).Select(f => f.Value).Order()).ShouldBe(hosts);
        JsonSerializer.Serialize(facts).ShouldNotContain("hunter2");
    }

    // ── The Dockerfile ───

    [Theory]
    [MemberData(nameof(Names))]
    public void TheDockerfile_IsTheRecordedOne(string name)
    {
        var actual = PythonDockerfile.Write(Recorded[name]);
        var recorded = Path.Combine(Folder, name + ".Dockerfile");

        if (!File.Exists(recorded) || File.ReadAllText(recorded).Replace("\r\n", "\n") != actual) File.WriteAllText(Path.Combine(Folder, name + ".actual"), actual);

        File.Exists(recorded).ShouldBeTrue($"no recorded Dockerfile; what was written is in {Folder}/{name}.actual");
        actual.ShouldBe(File.ReadAllText(recorded).Replace("\r\n", "\n"), $"when the change is meant, copy {Folder}/{name}.actual over the recorded one");
    }

    [Fact]
    public void EveryChoice_GivesExactVersions_AndRunsNothingOfTheProjectWithAllRights()
    {
        foreach (var choices in AllChoices())
        {
            var lines = PythonDockerfile.Write(choices).TrimEnd('\n').Split('\n');
            var beforeTheProject = lines.TakeWhile(l => !l.StartsWith("COPY")).ToList();

            lines.Where(l => l.StartsWith("FROM ")).Distinct().ShouldAllBe(l => Regex.IsMatch(l, @"^FROM python:3\.\d+\.\d+( AS build)?$"));
            Regex.Matches(string.Join('\n', lines), @"\b(uv|poetry|gunicorn|uvicorn)==").Count.ShouldBe(Regex.Matches(string.Join('\n', lines), @"\b(uv|poetry|gunicorn|uvicorn)==\d+\.\d+\.\d+(\s|$)").Count);
            beforeTheProject.ShouldContain("USER app", $"{choices}");
            lines.Last(l => l.StartsWith("USER ")).ShouldBe("USER app");
            JsonSerializer.Deserialize<string[]>(lines[^1]["CMD ".Length..]).Length.ShouldBe(3);
        }
    }

    [Fact]
    public void TheChoices_HoldNoText() => typeof(PythonBuildChoices).GetProperties().ShouldAllBe(p => p.PropertyType.IsEnum || p.PropertyType == typeof(bool));

    [Fact]
    public void EveryFileAndName_HasAWord() => (PythonFiles.Apps.Values.Order().ToArray(), PythonFiles.Names.Values.Order().ToArray()).ShouldSatisfyAllConditions(x => x.Item1.ShouldBe(Enum.GetValues<PythonAppFile>()), x => x.Item2.ShouldBe(Enum.GetValues<PythonAppName>()));

    // A project's own words are in none of them, whatever they are.
    [Theory]
    [InlineData("requirements.txt=django\nmanage.py=\nevil_name/wsgi.py=")]
    [InlineData("requirements.txt=x; evil_name\nProcfile=web: evil_name $(touch /tmp/x)")]
    public async Task NoWordOfTheProject_IsInTheScript(string files)
    {
        var plan = await new Squid.Core.Services.Publishing.Recipes.Build.BuildRecipe([new PythonBuild()]).RenderAsync(RecipeFacts.Context(await FactsOf(files)), CancellationToken.None);

        RecipeFacts.ScriptOf(plan).ShouldNotContain("evil_name");
        plan.Build.Dockerfile.ShouldNotContain("evil_name");
    }

    [Fact]
    public async Task TheScript_LooksForLoginsBeforeAnythingIsBuilt()
    {
        var script = RecipeFacts.ScriptOf(await new Squid.Core.Services.Publishing.Recipes.Build.BuildRecipe([new PythonBuild()]).RenderAsync(RecipeFacts.Context(await FactsOf("requirements.txt=flask\n" + Flask)), CancellationToken.None));

        script.ShouldContain("REFUSES_LOGINS_OF_PACKAGES=yes\n");
        script.ShouldContain("PROJECT_FILE='requirements.txt'\n");
        script.ShouldContain("  refuse_logins_of_packages\n  keep_only_what_may_be_built\n");
    }

    private static IEnumerable<PythonBuildChoices> AllChoices() =>
        from python in Enum.GetValues<PythonRelease>()
        from installer in Enum.GetValues<PythonInstaller>()
        from start in Enum.GetValues<PythonStart>()
        from file in Enum.GetValues<PythonAppFile>()
        from hasLock in new[] { true, false }
        select new PythonBuildChoices { Python = python, Installer = installer, Start = start, File = file, HasLockFile = hasLock };

    // One file on each line, as path=content; ~ is a line end in the content.
    private static Task<PackageFacts> FactsOf(string files)
    {
        var read = new List<(string Path, string Text)>();

        foreach (var line in files.Split('\n'))
        {
            if (line.StartsWith('~')) read[^1] = (read[^1].Path, read[^1].Text + "\n" + line[1..]);
            else read.Add((line.Split('=', 2)[0], line.Split('=', 2)[1].Replace('~', '\n')));
        }

        return Inspect.ZipAsync(read.ToArray());
    }
}
