using System.Linq;
using System.Text;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Publishing;
using static Squid.UnitTests.Services.Publishing.Recipes.RecipeFacts;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>The script for a project built with the Dockerfile its app was given, and for one that brings its own beside it.</summary>
public class AppDockerfilePlanTests
{
    private static async Task<DeploymentPlan> PlanAsync(string text, PackageFacts facts = null, string port = null, bool variables = false)
    {
        var context = Context(facts ?? Of());

        context.Dockerfile = text == null ? null : new AppDockerfileCheck().Check(text);
        context.PassesVariables = variables;
        if (port != null) context.GivenInputs = new Dictionary<string, string> { ["containerPort"] = port };

        return await new DockerfileRecipe().RenderAsync(context, CancellationToken.None);
    }

    private static async Task<string> ScriptAsync(string text, PackageFacts facts = null, string port = null, bool variables = false) => ScriptOf(await PlanAsync(text, facts, port, variables));

    // Neither what a deployment fills in nor what a template fills in may be found in a text a person wrote.
    [Fact]
    public async Task TheText_ReachesTheServerAsItWasWritten()
    {
        const string text = "FROM nginx:1.27\nEXPOSE 80\nLABEL v=\"#{Squid.Release.Number}\" n=\"{{AppName}}\"\nCMD [\"nginx\"]\n";
        var variables = new VariableDictionary();
        variables.Set("Squid.Release.Number", "1.2.3");

        var script = await ScriptAsync(text);
        var deployed = VariableExpander.ExpandString(script, variables);

        script.ShouldNotContain("FROM nginx");
        script.ShouldNotMatch(@"\{\{\w+\}\}");
        var encoded = System.Text.RegularExpressions.Regex.Match(deployed, "read_squid_var DOCKERFILE \"the Dockerfile\" '([^']*)'").Groups[1].Value;
        Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).ShouldBe(text);
    }

    [Theory]
    [InlineData("EXPOSE 80\n", null, null, "80")]
    [InlineData("EXPOSE 80\nEXPOSE 80/tcp\n", null, null, "80")]
    [InlineData("EXPOSE 80\n", "3000", null, "3000")]
    [InlineData("EXPOSE 80 81\n", null, "81", "0")]
    [InlineData("", null, "81", "0")]
    [InlineData("EXPOSE 80 81\n", null, null, "names more than one port: 80, 81")]
    [InlineData("", null, null, "has no EXPOSE")]
    public async Task ThePort_IsTheOneOfSquidYaml_ElseTheOnlyOneOfTheText_ElseAskedFor(string expose, string inSquidYaml, string given, string expected)
    {
        var text = $"FROM nginx:1.27\n{expose}CMD [\"nginx\"]\n";
        var facts = inSquidYaml == null ? Of() : Of((PackageFactKeys.SquidRunPort, inSquidYaml));

        if (int.TryParse(expected, out _))
        {
            (await ScriptAsync(text, facts, given)).ShouldContain($"\nCONTAINER_PORT={expected}\n");
            return;
        }

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(text, facts, given));

        (refused.Input, refused.Reason.Contains(expected, StringComparison.Ordinal)).ShouldBe(("containerPort", true));
    }

    // The image is asked whether it was built or used again, so nothing may return before that.
    [Theory]
    [InlineData("CMD serve --port $PORT\n", false, true)]
    [InlineData("CMD serve\n", true, true)]
    [InlineData("CMD serve\n", false, false)]
    [InlineData("# $PORT\nCMD serve\n", false, false)]
    public async Task ThePortIsGiven_WhenTheTextOrTheProjectNamesIt(string command, bool projectNamesIt, bool given)
    {
        var script = await ScriptAsync($"FROM nginx:1.27\nEXPOSE 80\n{command}", projectNamesIt ? Of((PackageFactKeys.PortNamed, PackageFactKeys.True)) : null);
        var prepare = script[script.IndexOf("prepare_image() {", StringComparison.Ordinal)..];
        prepare = prepare[..prepare.IndexOf("\n}\n", StringComparison.Ordinal)];

        prepare.EndsWith("\n  fi" + (given ? "\n  look_for_port_of_image \"$IMAGE\"" : ""), StringComparison.Ordinal).ShouldBeTrue(prepare);
        prepare.ShouldNotContain("return");
        script.Contains("--env \"PORT=$CONTAINER_PORT\"", StringComparison.Ordinal).ShouldBe(given);
    }

    // A Dockerfile that is not built must not decide anything about the one that is.
    [Fact]
    public async Task OneTheProjectBrings_GetsNoPort_BecauseTheOtherNamesIt()
    {
        (await ScriptAsync("FROM a\nCMD serve $PORT\n", Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")))).ShouldNotContain("PORT=$CONTAINER_PORT");
    }

    // Only a line that is said when it runs, and what is reported at the end.
    [Fact]
    public async Task OneTheProjectBrings_IsBuiltByTheScriptItAlwaysHad_WhichAlsoSaysThatTheOtherIsNotUsed()
    {
        const string text = "FROM nginx:1.27\nCMD serve\n";
        var facts = Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080"));
        var sha = new AppDockerfileCheck().Check(text).Sha256;

        var alone = await ScriptAsync(null, facts);
        var beside = await ScriptAsync(text, facts);

        var added = beside.Split('\n').Except(alone.Split('\n')).ToList();

        added.Count.ShouldBe(3);
        added.ShouldContain($"log \"The project's own Dockerfile is built. The one this app was given (SHA-256 {sha}) is kept and not used.\"");
        added.ShouldContain("    report publishResult port \"$HOST_PORT\" host \"$(machine_address)\" dockerfile project");
        alone.Split('\n').Except(beside.Split('\n')).ShouldBe(["    report publishResult port \"$HOST_PORT\" host \"$(machine_address)\""]);
    }

    [Fact]
    public async Task TheRun_SaysThatTheGivenOneIsBuilt_AndReportsIt()
    {
        const string text = "FROM nginx:1.27\nEXPOSE 80\nCMD serve\n";
        var sha = new AppDockerfileCheck().Check(text).Sha256;

        var script = await ScriptAsync(text);

        script.ShouldContain($"  log \"The project has no Dockerfile of its own, so the one this app was given is built (SHA-256 {sha}).\"\n");
        script.ShouldContain($"report publishResult port \"$HOST_PORT\" host \"$(machine_address)\" dockerfile app dockerfileSha256 {sha}\n");
    }

    [Theory]
    [InlineData("FROM nginx:1.27\nEXPOSE 80\n", true)]
    [InlineData("FROM nginx:1.27\nEXPOSE 80\nCMD serve\n", false)]
    public async Task ThePlan_SaysWhenTheImageDecidesHowTheAppStarts(string text, bool said) => (await PlanAsync(text)).Build.StartsAsItsImageDoes.ShouldBe(said);

    [Fact]
    public async Task AnAppWithVariables_GetsThemAsEveryOther()
    {
        var plan = await PlanAsync("FROM nginx:1.27\nEXPOSE 80\nCMD serve\n", variables: true);

        ScriptOf(plan).ShouldContain("docker_run_app -d --name");
        plan.Steps[1].Actions[0].Properties.ShouldContainKey(Squid.Message.Constants.SpecialVariables.Action.ScriptVariablesFilePrefix);
    }
}
