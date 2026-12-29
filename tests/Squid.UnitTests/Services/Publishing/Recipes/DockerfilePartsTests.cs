using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using static Squid.UnitTests.Services.Publishing.Recipes.RecipeFacts;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class DockerfilePartsTests
{
    private static readonly AppPart Web = new() { Name = "web", Public = true, Port = 3000 };

    private static RecipeRenderContext Context(params AppPart[] parts)
    {
        var context = RecipeFacts.Context(Of(Dockerfile()));

        context.Facts.Dockerfiles = ["Dockerfile", "api/Dockerfile", "docker/Dockerfile.worker"];
        context.Parts = parts;

        return context;
    }

    private static async Task<PlanAction> RunActionAsync(RecipeRenderContext context) => (await new DockerfileRecipe().RenderAsync(context, CancellationToken.None)).Steps[1].Actions[0];

    private static async Task<string> ScriptAsync(RecipeRenderContext context) => (await RunActionAsync(context)).Properties[SpecialVariables.Action.ScriptBody];

    private static string Encoded(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData(null, null, "Dockerfile", "")]
    [InlineData(null, ".", "Dockerfile", "")]
    [InlineData(null, "api", "api/Dockerfile", "api")]
    [InlineData("docker/Dockerfile.worker", null, "docker/Dockerfile.worker", "")]
    [InlineData("docker/Dockerfile.worker", "api", "docker/Dockerfile.worker", "api")]
    public async Task APart_SaysWhatItIsBuiltFrom(string dockerfile, string folder, string built, string from)
    {
        var script = await ScriptAsync(Context(Web, new AppPart { Name = "worker", Dockerfile = dockerfile, Folder = folder, Stage = "run", Command = "go \"\" now" }));

        script.ShouldContain($"\nadd_part 'worker' '{Encoded(built)}' '{Encoded(from)}' '{Encoded("run")}' '{Encoded("go")} - {Encoded("now")}'\n");
        script.ShouldContain("\nPUBLIC_PART=0\n");
        script.ShouldContain("\nCONTAINER_PORT=3000\n");
    }

    [Fact]
    public async Task TheStep_HoldsTheWholeListOfParts()
    {
        AppPart[] parts = [Web, new() { Name = "worker", Command = "work --now" }];

        PartsJson.TryRead((await RunActionAsync(Context(parts))).Properties[PartsJson.Property]).ShouldBe(parts);
        PartsJson.TryRead((await RunActionAsync(WithPort(Context()))).Properties[PartsJson.Property]).ShouldBeEmpty("it had parts, and its script takes them away");
        (await RunActionAsync(WithPort(RecipeFacts.Context(Of(Dockerfile()))))).Properties.ShouldNotContainKey(PartsJson.Property, "it never had any");
    }

    private static RecipeRenderContext WithPort(RecipeRenderContext context)
    {
        context.GivenInputs = new Dictionary<string, string> { [PlanInputNames.ContainerPort] = "80" };

        return context;
    }

    // An older server reads one prefix, so it is one; the check whether kept steps read a variable looks for the full ones.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheVariables_AreAskedForWithOnePrefix_AndBothKindsAreNamed(bool passes)
    {
        var context = Context(Web, new AppPart { Name = "worker" });
        context.PassesVariables = passes;

        var action = await RunActionAsync(context);
        var script = action.Properties[SpecialVariables.Action.ScriptBody];

        action.Properties.GetValueOrDefault(SpecialVariables.Action.ScriptVariablesFilePrefix).ShouldBe(passes ? "Squid.Publish." : null);
        script.Contains(AppVariableNames.Prefix).ShouldBe(passes);
        script.Contains(AppVariableNames.PartPrefix).ShouldBe(passes);
    }

    [Fact]
    public async Task ThePublicPart_NeedsAPort_FromItselfOrTheRequest()
    {
        var web = Web with { Port = null };
        var worker = new AppPart { Name = "worker", Port = 9000 };

        (await RefusedAsync(Context(web, worker))).ShouldContain("'web' is public and has no port");
        (await ScriptAsync(WithPort(Context(web, worker)))).ShouldContain("\nCONTAINER_PORT=0\n");
    }

    [Theory]
    [InlineData("jobs/Dockerfile", null, "the Dockerfile of the part 'worker', jobs/Dockerfile, is not in this version")]
    [InlineData(null, "jobs", "the Dockerfile of the part 'worker', jobs/Dockerfile, is not in this version")]
    [InlineData("api/dockerfile", null, "api/dockerfile, is not in this version")]
    [InlineData("build/worker.docker", null, null)]   // another name: not known to be missing
    public async Task APartWithoutItsDockerfile_IsRefused_WhenThatIsKnown(string dockerfile, string folder, string reason)
    {
        var context = Context(Web, new AppPart { Name = "worker", Dockerfile = dockerfile, Folder = folder });

        if (reason == null) await ScriptAsync(context);
        else (await RefusedAsync(context)).ShouldContain(reason);

        context.Facts.Dockerfiles = null;
        await ScriptAsync(context);
    }

    [Fact]
    public async Task AnEmptyList_NeedsTheDockerfileAtTheTop()
    {
        var context = WithPort(Context());
        context.Facts.Dockerfiles = ["api/Dockerfile"];

        (await RefusedAsync(context)).ShouldContain("no Dockerfile at its top");
    }

    [Fact]
    public async Task ACommandWithAnOpenQuote_IsRefused() => (await RefusedAsync(Context(Web, new AppPart { Name = "worker", Command = "say 'it" }))).ShouldContain("'worker' has a quote that is not closed");

    private static async Task<string> RefusedAsync(RecipeRenderContext context)
    {
        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => new DockerfileRecipe().RenderAsync(context, CancellationToken.None));

        refused.Input.ShouldBe(AppPartRules.Field);

        return refused.Reason;
    }

    // As in the scripts of one part: every value of the deployment comes encoded, and nothing else looks like one.
    [Fact]
    public async Task WhatThePersonWrote_IsNeverPlainTextInTheScript()
    {
        const string hostile = "x #{Squid.Project.Name} '$(id)' {{AppName}}";
        var context = Context(Web, new AppPart { Name = "worker", Folder = hostile, Dockerfile = hostile, Stage = hostile, Command = hostile.Replace("'", "\"") });
        context.PassesVariables = true;

        var script = await ScriptAsync(context);

        script.ShouldNotContain("$(id)");
        script.ShouldNotContain("Squid.Project.Name");
        var withoutConditions = System.Text.RegularExpressions.Regex.Replace(script, @"'#\{if ([\w.]+)\}(#\{\1 \| ToBase64\})#\{/if\}'", "'$2'");
        System.Text.RegularExpressions.Regex.Matches(withoutConditions, "'#\\{[^}']+ \\| ToBase64\\}'").Count.ShouldBe(System.Text.RegularExpressions.Regex.Matches(withoutConditions, "#\\{").Count);
    }

    // The part's own value wins, whatever the case of the names; nothing of another part is read.
    [Fact]
    public async Task ThePartsVariables_AreItsOwnAndTheApps()
    {
        if (!File.Exists("/bin/bash")) return;

        var context = Context(Web, new AppPart { Name = "worker" });
        context.PassesVariables = true;

        var script = await ScriptAsync(context);
        var start = script.IndexOf("load_variables_of() {", StringComparison.Ordinal);
        var function = script[start..(script.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
        var lines = "Env.A YQ==\nEnv.Level YXBw\nEnv.EMPTY \nPartEnv.WORKER.LEVEL d29ya2Vy\nPartEnv.worker.X.Y eA==\nPartEnv.web.SECRET cw==\nPartEnv.worker2.OTHER bw==\nInput.HostPort ODA=\nOwned eA==\n";
        var info = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true };

        info.ArgumentList.Add("-c");
        info.ArgumentList.Add($"set -euo pipefail; {function}\nread_app_variables() {{ printf '%s' \"$APP_VARIABLES\"; }}\nALL_VARIABLES=\"$1\"\nload_variables_of worker");
        info.ArgumentList.Add("bash");
        info.ArgumentList.Add(lines);

        using var process = Process.Start(info)!;
        var read = await process.StandardOutput.ReadToEndAsync();

        read.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(["LEVEL d29ya2Vy", "X.Y eA==", "A YQ==", "EMPTY "]);
    }
}
