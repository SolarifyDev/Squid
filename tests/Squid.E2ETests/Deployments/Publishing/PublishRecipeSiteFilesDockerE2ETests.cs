using System.Net;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>Which files of a package a static site serves. Fidelity tier: HIGH, see <see cref="PublishRecipeDockerTest"/>.</summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public class PublishRecipeSiteFilesDockerE2ETests : PublishRecipeDockerTest
{
    private static readonly (string Path, string Content)[] Files =
    [
        ("site/index.html", "home"),
        ("site/.hidden", "left out"),
        ("site/.folder/deep/page.html", "left out"),
        ("site/a/b/.hidden", "left out"),
        ("site/a/.folder/page.html", "left out"),
        ("site/a/.well-known/page.html", "left out"),
        ("site/a/page.html", "deep"),
        ("site/a folder/.hidden name", "left out"),
        ("site/a folder/a page.html", "spaces"),
        ("site/-dash.html", "dash"),
        ("site/two.dots.html", "dots"),
        ("site/.well-known/page.txt", "known"),
        ("site/.well-known/deep/page.txt", "known and deep"),
        ("site/.well-known/.hidden", "left out"),
        ("site/.well-known-not/page.txt", "left out")
    ];

    [Fact]
    public async Task ASite_ServesItsVisibleFiles_AndTheWellKnownFolder_AndNothingElse()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp { AfterExtraction = AddWhatAZipCannotHold };

        await app.UseServerImageAsync();

        var run = await app.DeployAsync(new StaticSiteRecipe(), Files);

        run.ExitCode.ShouldBe(0, run.Describe("a site with hidden files has to be published without them"));

        foreach (var (path, content) in new[] { ("/", "home"), ("/a/page.html", "deep"), ("/a%20folder/a%20page.html", "spaces"), ("/-dash.html", "dash"), ("/two.dots.html", "dots"), ("/link-to-a-page", "deep"), ("/.well-known/page.txt", "known"), ("/.well-known/deep/page.txt", "known and deep") })
            (await app.GetAsync(path)).ShouldBe(content, path);

        foreach (var path in new[] { "/.hidden", "/.folder/deep/page.html", "/a/b/.hidden", "/a/.folder/page.html", "/a/.well-known/page.html", "/a%20folder/.hidden%20name", "/.well-known/.hidden", "/.well-known-not/page.txt", "/.two%0Alines", "/link-to-a-file", "/link-to-a-folder/page.html", "/%2Ehidden" })
            (await app.StatusAsync(path)).ShouldBe(HttpStatusCode.NotFound, path);

        Run("docker", ["restart", "-t", "1", app.ContainerName], null, TimeSpan.FromSeconds(60)).ExitCode.ShouldBe(0);

        (await PublishedApp.GetFromRestoredAsync(app.HostPort, "/a/page.html")).ShouldBe("deep", "as after a restart of the server");
        (await app.StatusAsync("/.hidden")).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WhatIsLeftOut_IsNamedInTheLog_AndStaysInThePackage()
    {
        if (!DockerHost.IsUsable()) return;

        string folder = null;
        using var app = new PublishedApp { AfterExtraction = f => { folder = f; AddWhatAZipCannotHold(f); } };

        await app.UseServerImageAsync();

        var run = await app.DeployAsync(new StaticSiteRecipe(), Files);
        var lines = run.Output.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var said = Array.FindIndex(lines, l => l.StartsWith("Not part of the site", StringComparison.Ordinal));

        said.ShouldBeGreaterThanOrEqualTo(0, run.Describe("the log has to say that files were left out"));
        lines[said].ShouldContain(": 9.");
        lines.Skip(said + 1).TakeWhile(l => l.StartsWith("  ./", StringComparison.Ordinal)).Count().ShouldBeInRange(3, 5);
        run.Output.ShouldNotContain("left out\n");
        Files.ShouldAllBe(f => File.ReadAllText(Path.Combine(folder, f.Path)) == f.Content);
    }

    [Fact]
    public async Task ASiteWithoutHiddenFiles_SaysNothingAboutThem()
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await app.UseServerImageAsync();

        var run = await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "home"), (".well-known/page.txt", "known")]);

        run.ExitCode.ShouldBe(0, run.Describe("a plain site"));
        run.Output.ShouldNotContain("Not part of the site");
    }

    [Theory]
    [InlineData("rm", 1)] // the command says that it could not take the files away
    [InlineData("rm", 0)] // ... or it says nothing
    [InlineData("find", 1)] // it cannot even be said which files they are
    public async Task FilesThatCannotBeLeftOut_FailThePublish_AndTheVersionOnlineStays(string tool, int exitCode)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await app.UseServerImageAsync();
        var first = await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "one")]);

        first.ExitCode.ShouldBe(0, first.Describe("the version that has to stay online"));

        var before = app.StartedAt();
        var image = await BuildServerThatKeepsFilesAsync(app, tool, exitCode);

        try
        {
            app.Constants["SERVER_IMAGE"] = image;

            var run = await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "two"), (".hidden", "left out")], "1.0.1", healthTimeoutSeconds: 15);

            run.ExitCode.ShouldNotBe(0, run.Describe("a site that could not leave its hidden files out must not go online"));
            run.Output.ShouldContain("could not be left out", Case.Sensitive, run.Describe("the reason has to be the files"));
            (await app.GetAsync("/")).ShouldBe("one");
            app.StartedAt().ShouldBe(before, "the version online must not be touched");
        }
        finally
        {
            Run("docker", ["rmi", "-f", image], null, TimeSpan.FromSeconds(60));
        }
    }

    [Theory]
    [InlineData("1.9.11")]
    [InlineData("1.9.17")]
    public async Task GoingBackToAVersionOfAnEarlierSquid_ServesItsVisibleFilesOnly(string squid)
    {
        if (!DockerHost.IsUsable()) return;

        using var app = new PublishedApp();

        await app.UseServerImageAsync();
        (await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "two")], "1.0.1")).ExitCode.ShouldBe(0);

        app.ScriptOfRelease = ReleasedSiteScript.Exchange(ReleasedSiteScripts.Read(squid));
        app.Constants["CONTAINER_NAME_BASE"] = $"'{ContainerAppPlan.ContainerNameBase(app.PackageId)}'";

        var run = await app.DeployAsync(new StaticSiteRecipe(), [("index.html", "one"), ("a/page.html", "deep"), (".well-known/page.txt", "known"), (".hidden", "left out"), ("a/.folder/page.html", "left out"), (".well-known/.hidden", "left out")]);

        run.ExitCode.ShouldBe(0, run.Describe("a release of an earlier Squid still has to be deployed"));
        app.ContainersOf().ShouldBe([app.ContainerName]);
        foreach (var (path, content) in new[] { ("/", "one"), ("/a/page.html", "deep"), ("/.well-known/page.txt", "known") }) (await app.GetAsync(path)).ShouldBe(content, path);
        foreach (var path in new[] { "/.hidden", "/a/.folder/page.html", "/.well-known/.hidden" }) (await app.StatusAsync(path)).ShouldBe(HttpStatusCode.NotFound, path);
    }

    private static async Task<string> BuildServerThatKeepsFilesAsync(PublishedApp app, string tool, int exitCode)
    {
        var image = $"squid-e2e-keeps-files-{Guid.NewGuid():N}"[..40];
        var context = Path.Combine(app.Root, image);

        Directory.CreateDirectory(context);
        await File.WriteAllTextAsync(Path.Combine(context, tool), $"#!/bin/sh\nexit {exitCode}\n");
        await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), $"FROM {app.ServerImage}\nCOPY --chmod=755 {tool} /usr/local/bin/{tool}\n");

        var built = Run("docker", ["build", "-q", "-t", image, context], null, TimeSpan.FromMinutes(2));

        built.ExitCode.ShouldBe(0, built.Describe("the server image that keeps files could not be built"));

        return image;
    }

    private static void AddWhatAZipCannotHold(string folder)
    {
        var site = Path.Combine(folder, "site");

        File.WriteAllText(Path.Combine(site, ".two\nlines"), "left out");
        File.CreateSymbolicLink(Path.Combine(site, "link-to-a-page"), "a/page.html");
        File.CreateSymbolicLink(Path.Combine(site, "link-to-a-file"), ".hidden");
        File.CreateSymbolicLink(Path.Combine(site, "link-to-a-folder"), "a/.folder");
    }
}
