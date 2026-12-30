using System.Linq;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using static Squid.UnitTests.Services.Publishing.Recipes.RecipeFacts;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class DockerfileRecipeTests
{
    private readonly DockerfileRecipe _recipe = new();

    [Fact]
    public void Match_Dockerfile_Fits_AndOutscoresStaticSite()
    {
        _recipe.Match(Of(Dockerfile())).Score.ShouldBe(DockerfileRecipe.FitsScore);
    }

    [Fact]
    public void Match_NoDockerfile_DoesNotApply()
    {
        _recipe.Match(Of(Static())).Score.ShouldBe(0);
    }

    [Fact]
    public async Task Render_BuildsAndRuns_AfterDeployPackage()
    {
        var plan = await _recipe.RenderAsync(Context(Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")), "Acme.Api"), CancellationToken.None);

        plan.Steps.Select(s => s.Name).ShouldBe(["Deploy package", "Build and run"]);
        plan.Steps[0].Actions[0].Package.PackageId.ShouldBe("Acme.Api");

        var script = ScriptOf(plan);

        script.ShouldContain("CONTAINER_PORT=8080");
        script.ShouldContain("'#{Squid.Release.Number | ToBase64}'");
        script.ShouldContain("'#{Squid.Action[Deploy package].Output.Squid.Action.Package.InstallationDirectoryPath | ToBase64}'");
        script.ShouldContain("'#{Squid.Publish.Input.hostPort | ToBase64}'");
        script.ShouldContain("docker build");
        script.ShouldNotMatch(@"\{\{\w+\}\}");
    }

    [Theory]
    [InlineData("3000", "8080", "3000")]
    [InlineData(null, "8080", "8080")]
    public async Task Render_ContainerPort_IsSquidYamlThenExpose(string runPort, string expose, string expected)
    {
        var facts = Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, expose));

        if (runPort != null) facts.Values[PackageFactKeys.SquidRunPort] = runPort;

        ScriptOf(await _recipe.RenderAsync(Context(facts), CancellationToken.None)).ShouldContain($"CONTAINER_PORT={expected}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OnlyAProjectThatNamesPort_IsGivenOne(bool variables, bool parts)
    {
        var without = await ScriptAsync(named: false);
        var with = await ScriptAsync(named: true);

        without.ShouldNotContain("PORT=$CONTAINER_PORT");
        without.ShouldNotContain("docker_run_with_port");
        without.ShouldNotContain("look_for_port_of_image");
        with.ShouldContain($"  {(variables ? "docker_run_app" : "docker run")} --env \"PORT=$CONTAINER_PORT\" \"$@\"\n");
        with.ShouldContain("\n  docker_run_with_port ");
        with.ShouldContain($"\n  look_for_port_of_image \"{(parts ? "${PART_IMAGES[$PUBLIC_PART]}" : "$IMAGE")}\"\n");
        with.ShouldNotMatch(@"\{\{\w+\}\}");

        async Task<string> ScriptAsync(bool named)
        {
            var facts = Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"));

            if (named) facts.Values[PackageFactKeys.PortNamed] = PackageFactKeys.True;

            return ScriptOf(await _recipe.RenderAsync(new RecipeRenderContext { PackageId = "Acme.Web", Facts = facts, TargetRoles = ["web"], PassesVariables = variables, Parts = parts ? [] : null }, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Render_NoPortAnywhere_AsksForOne()
    {
        var ex = await Should.ThrowAsync<RecipeInputInvalidException>(() => _recipe.RenderAsync(Context(Of(Dockerfile())), CancellationToken.None));

        ex.Input.ShouldBe("containerPort");
        ex.Message.ShouldContain("squid.yaml");
        ex.Message.ShouldContain("EXPOSE");
    }

    [Theory]
    [InlineData("3000", false)]
    [InlineData(" ", true)]
    public async Task Render_NoPortAnywhere_TakesTheGivenOne_AndKeepsItOutOfTheProcess(string given, bool refused)
    {
        var context = Context(Of(Dockerfile()));

        context.GivenInputs = new Dictionary<string, string> { ["ContainerPort"] = given };

        if (refused)
        {
            await Should.ThrowAsync<RecipeInputInvalidException>(() => _recipe.RenderAsync(context, CancellationToken.None));
            return;
        }

        var script = ScriptOf(await _recipe.RenderAsync(context, CancellationToken.None));

        script.ShouldNotContain(given, Case.Sensitive, "every environment shares the process, so one environment's port must not be in it");
        script.ShouldContain("CONTAINER_PORT=0");
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("70000")]
    [InlineData("-1")]
    public async Task Render_NonsensePort_IsInvalid(string port)
    {
        await Should.ThrowAsync<RecipeInputInvalidException>(() => _recipe.RenderAsync(Context(Of(Dockerfile(), (PackageFactKeys.SquidRunPort, port))), CancellationToken.None));
    }

    [Fact]
    public async Task Render_WrappedArchive_BuildsInsideTheRootFolder()
    {
        var script = ScriptOf(await _recipe.RenderAsync(Context(Of(Dockerfile(), Root("app"), (PackageFactKeys.DockerfileExposePort, "80"))), CancellationToken.None));

        script.ShouldContain("BUILD_SUB_PATH='app'");
    }

    [Fact]
    public async Task Render_HostileAppName_NeverReachesTheScriptUnquoted()
    {
        var script = ScriptOf(await _recipe.RenderAsync(Context(Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "80")), "a'; rm -rf / #"), CancellationToken.None));

        script.ShouldContain("APP_NAME='a'\\''; rm -rf / #'");
        script.ShouldContain("CONTAINER_NAME_BASE='squid-a-rm-rf'");
    }

    [Fact]
    public async Task AnAppWithoutVariables_HasNoTraceOfThem_AndOneWithThemAsksForTheFile()
    {
        var context = Context(Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")));
        var without = await new DockerfileRecipe().RenderAsync(context, CancellationToken.None);

        context.PassesVariables = true;
        var with = await new DockerfileRecipe().RenderAsync(context, CancellationToken.None);

        without.Steps[1].Actions[0].Properties.ShouldNotContainKey(SpecialVariables.Action.ScriptVariablesFilePrefix);
        ScriptOf(without).ShouldNotContain("squid-variables");
        with.Steps[1].Actions[0].Properties[SpecialVariables.Action.ScriptVariablesFilePrefix].ShouldBe("Squid.Publish.Env.");
        with.Steps[0].Actions[0].Properties.ShouldNotContainKey(SpecialVariables.Action.ScriptVariablesFilePrefix, "only the step that runs the app needs them");
        ScriptOf(with).ShouldContain("docker_run_app -d --name");
        ScriptOf(with).ShouldContain("VARIABLES_FILE=squid-variables.txt");
        AppVariableNames.Name("TOKEN").ShouldBe("Squid.Publish.Env.TOKEN", "stored variables carry this name");
    }
}
