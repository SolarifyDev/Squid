using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;
using static Squid.UnitTests.Services.Publishing.Recipes.RecipeFacts;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>What the scripts of an app that keeps a folder have, and that nobody else's has any of it. What the script does is tested on a real Docker (PublishRecipeKeepFilesDockerE2ETests).</summary>
public class KeptFilesTests
{
    private static async Task<string> ScriptAsync(IDeployRecipe recipe, bool keeps, bool variables = false)
    {
        var context = Context(recipe is BuildRecipe ? Node(site: false) : Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")));
        (context.KeepsFiles, context.PassesVariables) = (keeps, variables);

        return ScriptOf(await recipe.RenderAsync(context, CancellationToken.None));
    }

    public static TheoryData<IDeployRecipe> Recipes => [new DockerfileRecipe(), new BuildRecipe()];

    [Theory]
    [MemberData(nameof(Recipes))]
    public async Task AnAppThatKeepsNothing_HasNothingOfItInItsScript(IDeployRecipe recipe)
    {
        var script = await ScriptAsync(recipe, keeps: false);

        foreach (var word in new[] { "keep_folder", "take_files_over", "settle_files", "volume" }) script.ShouldNotContain(word, Case.Insensitive);
    }

    [Theory]
    [MemberData(nameof(Recipes))]
    public async Task AnAppThatKeepsAFolder_TakesTheFilesOver_WhileNoVersionRuns(IDeployRecipe recipe)
    {
        var script = await ScriptAsync(recipe, keeps: true);
        var swap = script[script.IndexOf("\nswap_in() {", StringComparison.Ordinal)..];

        InOrder(swap, "docker stop \"$CONTAINER_NAME\"", "docker rename \"$CONTAINER_NAME\" \"$PREVIOUS_NAME\"", "\n  take_files_over\n", "start_on_host_port");
        InOrder(script[script.IndexOf("\non_exit() {", StringComparison.Ordinal)..], "\n  rollback_swap", "\n  settle_files", "\n  exit \"$code\"");
        InOrder(script, "\nfind_kept_files\n", "\nprepare_image\n", "\nuse_empty_folder\n", "\nverify_candidate\n", "\nswap_in\n", "\nkeep_new_files\n");
    }

    [Theory]
    [InlineData(false, "docker run ")]
    [InlineData(true, "docker_run_app ")]
    public async Task TheFolder_IsAddedToWhateverStartsTheContainer(bool variables, string starts)
    {
        (await ScriptAsync(new DockerfileRecipe(), keeps: true, variables)).ShouldContain($"docker_run_keeping() {{ {starts}${{FILES_MOUNT[@]+");
    }

    [Fact]
    public async Task TheFolder_ReachesTheScriptEncoded_AndChangesNoProcess()
    {
        var script = await ScriptAsync(new DockerfileRecipe(), keeps: true);

        script.ShouldContain($"read_optional_squid_var KEEP_FOLDER \"the folder to keep\" '#{{if Squid.Publish.Input.keepFolder}}#{{Squid.Publish.Input.keepFolder | ToBase64}}#{{/if}}'");
        System.Text.RegularExpressions.Regex.Matches(script, "keepFolder").Count.ShouldBe(2, "nowhere else");
    }

    // The name is what the server gives to each target when the deployment runs. Without it nobody would notice that the files are gone.
    [Fact]
    public async Task WhatHasToBeThere_ReachesTheScript_AndIsAskedForWhereverNoFilesAreFound()
    {
        var script = await ScriptAsync(new DockerfileRecipe(), keeps: true);

        KeptFiles.KnownVariable.ShouldBe("Squid.Publish.KeptFiles");
        script.ShouldContain("read_optional_squid_var KNOWN_FILES \"the files it kept here\" '#{if Squid.Publish.KeptFiles}#{Squid.Publish.KeptFiles | ToBase64}#{/if}'");
        var find = script[script.IndexOf("\nfind_kept_files() {", StringComparison.Ordinal)..];
        InOrder(find, "if is_one_of \"$FILES_BEFORE\" \"$volumes\"; then return 0; fi", "\n  fail_if_files_are_elsewhere\n", "\n  fail_if_files_are_gone \"$volumes\"\n", "fail_unclear");
        InOrder(script[script.IndexOf("\nkeep_new_files() {", StringComparison.Ordinal)..], "remove_files_volume \"$older\"", "report keptFiles folder \"$KEEP_FOLDER\" volume \"$current\" before \"$before\"");
    }

    // With -a the copy changes the owner, or fails for a user that is only a number.
    [Fact]
    public async Task TheFiles_AreNeverCopiedWithA()
    {
        var copies = (await ScriptAsync(new DockerfileRecipe(), keeps: true)).Split('\n').Where(l => l.Contains("docker cp", StringComparison.Ordinal)).ToList();

        copies.Count.ShouldBeGreaterThanOrEqualTo(2);
        copies.ShouldAllBe(l => !System.Text.RegularExpressions.Regex.IsMatch(l, @"docker cp(\s.*)?\s(-\w*a\w*|--archive)\b"));
    }

    [Fact]
    public async Task NothingOfTheServer_IsShownToTheContainer()
    {
        var script = await ScriptAsync(new DockerfileRecipe(), keeps: true);

        script.ShouldNotContain("type=bind");
        System.Text.RegularExpressions.Regex.IsMatch(script, @"docker (run|create)[^\n]*\s(-v|--volume)[\s=]").ShouldBeFalse();
        script.ShouldNotContain("prune");
    }

    [Fact]
    public async Task AnAppThatHasOrHadParts_IsRefused()
    {
        foreach (var parts in new AppPart[][] { [], [new AppPart { Name = "web", Public = true, Port = 80 }, new AppPart { Name = "worker" }] })
        {
            var context = Context(Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")));
            (context.KeepsFiles, context.Parts) = (true, parts);

            (await Should.ThrowAsync<RecipeInputInvalidException>(() => new DockerfileRecipe().RenderAsync(context, CancellationToken.None))).Input.ShouldBe("keepFolder");
        }
    }

    [Fact]
    public void TheLimit_IsPinned() => KeptFiles.LimitMegabytes.ShouldBe(1024);

    private static void InOrder(string text, params string[] parts)
    {
        var at = 0;

        foreach (var part in parts)
        {
            var found = text.IndexOf(part, at, StringComparison.Ordinal);

            found.ShouldBeGreaterThanOrEqualTo(0, $"'{part.Trim()}' has to come after what is before it");
            at = found + part.TrimEnd('\n').Length;
        }
    }
}
