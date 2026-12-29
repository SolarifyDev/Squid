using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: MEDIUM (mock). What the script for a Dockerfile an app was given does with the project's folder, run by the real bash on real files, without Docker.
/// <see cref="PublishRecipeAppDockerfileDockerE2ETests"/> runs the whole script against Docker.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
public sealed class PublishRecipeAppDockerfileScriptE2ETests : PublishRecipeDockerTest, IDisposable
{
    private const string Text = "FROM busybox:1.36\nEXPOSE 8080\nCMD [\"httpd\", \"-f\"]\n";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"squid-e2e-appdf-{Guid.NewGuid():N}");

    public PublishRecipeAppDockerfileScriptE2ETests() => Directory.CreateDirectory(_folder);

    // Docker lets the last line that fits a file decide, so what Squid leaves out has to come last: "!**" of a project must not bring a private file back.
    [Theory]
    [InlineData("docs\n!**\n")]
    [InlineData("docs\n!**")]
    [InlineData("docs\r\n!**\r\n")]
    public async Task WhatTheProjectLeavesOut_ComesFirst_AndSquidsLinesLast(string ignored)
    {
        if (OperatingSystem.IsWindows()) return;

        await File.WriteAllTextAsync(Path.Combine(_folder, ".dockerignore"), ignored);
        await File.WriteAllTextAsync(Path.Combine(_folder, ".env"), "VITE_A=1\nSECRET=2\n");

        var ended = await RunAsync($"BUILD_DIR='{_folder}'; keep_only_what_may_be_built_nor_is_ignored");

        ended.ExitCode.ShouldBe(0, ended.Describe("cleaning the folder must work"));
        (await File.ReadAllLinesAsync(Path.Combine(_folder, ".dockerignore"))).Where(l => l.Length > 0).ShouldBe(["docs", "!**", "**/.git", "**/node_modules", "**/.env*", "**/.npmrc", "**/bunfig.toml", "!.env"]);
        (await File.ReadAllTextAsync(Path.Combine(_folder, ".env"))).ShouldBe("VITE_A=1\n");
    }

    [Fact]
    public async Task AnIgnoreFileThatIsALink_IsNeitherReadNorWrittenThrough()
    {
        if (OperatingSystem.IsWindows()) return;

        var project = Path.Combine(_folder, "project");
        var outside = Path.Combine(_folder, "outside.txt");
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(outside, "private-1\n");
        File.CreateSymbolicLink(Path.Combine(project, ".dockerignore"), outside);

        (await RunAsync($"BUILD_DIR='{project}'; keep_only_what_may_be_built_nor_is_ignored")).ExitCode.ShouldBe(0);

        (await File.ReadAllTextAsync(Path.Combine(project, ".dockerignore"))).ShouldNotContain("private-1");
        (await File.ReadAllTextAsync(outside)).ShouldBe("private-1\n");
    }

    // The script removes files in the folder it builds.
    [Fact]
    public async Task AFolderThatLeadsElsewhere_IsNeverTouched()
    {
        if (OperatingSystem.IsWindows()) return;

        var elsewhere = Path.Combine(_folder, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(Path.Combine(_folder, "install"));
        await File.WriteAllTextAsync(Path.Combine(elsewhere, ".env"), "SECRET=1");
        Directory.CreateSymbolicLink(Path.Combine(_folder, "install", "app"), elsewhere);

        var ended = await RunAsync($"INSTALL_DIR='{_folder}/install'; BUILD_SUB_PATH=app; open_build_folder; keep_only_what_may_be_built_nor_is_ignored");

        ended.ExitCode.ShouldNotBe(0);
        ended.Output.ShouldContain("is a link to another place");
        (await File.ReadAllTextAsync(Path.Combine(elsewhere, ".env"))).ShouldBe("SECRET=1");
    }

    // The image of a version that comes back is there already. The app needs its port all the same.
    [Theory]
    [InlineData(true, "LOOKED")]
    [InlineData(false, "ROOM BUILT LOOKED")]
    public async Task TheImageIsAskedForItsPort_WhetherItWasBuiltOrWasThere(bool wasThere, string happened)
    {
        if (OperatingSystem.IsWindows()) return;

        var stand = $"open_build_folder() {{ :; }}; keep_only_what_may_be_built_nor_is_ignored() {{ :; }}; build_checksum() {{ echo x; }}; reuse_built_image() {{ {(wasThere ? "true" : "false")}; }}; require_room() {{ echo ROOM; }}; build_image() {{ echo BUILT; }}; look_for_port_of_image() {{ echo LOOKED; }}; CONTAINER_NAME=a";

        var ended = await RunAsync($"{stand}; prepare_image", Text + "# next\nENV A=$PORT\n");

        ended.ExitCode.ShouldBe(0, ended.Describe("preparing the image must work"));
        string.Join(' ', ended.Output.Split('\n').Select(l => l.Trim()).Where(l => l is "ROOM" or "BUILT" or "LOOKED")).ShouldBe(happened);
        ended.Output.ShouldContain(new AppDockerfileCheck().Check(Text + "# next\nENV A=$PORT\n").Sha256);
    }

    // The real script up to where it begins to act, with a stand-in for each value of a deployment, and then the call under test.
    private static async Task<ScriptRun> RunAsync(string call, string text = Text)
    {
        var plan = await new DockerfileRecipe().RenderAsync(new RecipeRenderContext { PackageId = "app", Facts = new PackageFacts(), TargetRoles = ["web"], Dockerfile = new AppDockerfileCheck().Check(text) }, CancellationToken.None);
        var script = plan.Steps[1].Actions[0].Properties["Squid.Action.Script.ScriptBody"];
        var begins = script.LastIndexOf("\nrequire_docker\n", StringComparison.Ordinal);

        begins.ShouldBeGreaterThan(0, "the script no longer begins to act with require_docker");

        var functions = Regex.Replace(Regex.Replace(script[..begins], "'#\\{if [^']*'", "''"), "'#\\{[^']*'", "'ODA4MA=='");

        return Run("/bin/bash", ["-c", functions + "\n" + call], null, TimeSpan.FromSeconds(30));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
