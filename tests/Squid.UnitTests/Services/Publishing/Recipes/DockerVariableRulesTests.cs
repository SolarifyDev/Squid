using System.Diagnostics;
using System.IO;
using System.Linq;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using static Squid.UnitTests.Services.Publishing.Recipes.RecipeFacts;

namespace Squid.UnitTests.Services.Publishing.Recipes;

/// <summary>A variable that can be stored must be one the script passes on: the rule used when it is stored is held against the script's own check, run in real bash.</summary>
public class DockerVariableRulesTests
{
    [Fact]
    public async Task TheRule_AndTheScript_SayTheSameOfEveryName()
    {
        if (!File.Exists("/bin/bash")) return;

        var reserved = DockerVariableRules.ReservedCasePattern.Split('|').Select(n => n.Replace("*", "X")).ToList();
        string[] names = [.. reserved, .. reserved.Select(n => n.ToLowerInvariant()), "TOKEN", "_token", "MY_PATH", "PATHS", "HOMEPAGE", "XDOCKER_HOST", "PROXY", "A-B", "a.b", "1A", "ConnectionStrings:Default", "ÉTÉ"];

        var script = await FunctionAsync("require_harmless_to_docker");
        var said = Bash("fail() { printf '%s\\n' \"$1\"; exit 1; }\n" + script + "\nfor name in \"$@\"; do ( require_harmless_to_docker \"$name\"; echo ) || true; done", names);

        said.Split('\n')[..names.Length].ShouldBe(names.Select(n => DockerVariableRules.WhyNot(n, "two\nlines") ?? ""));
        reserved.ShouldAllBe(n => DockerVariableRules.WhyNot(n, "two\nlines") != null);
        DockerVariableRules.WhyNot("TOKEN", "two\nlines").ShouldBeNull();
    }

    [Fact]
    public async Task AValueTheRulePutsOnALine_IsOneTheScriptPutsThereToo()
    {
        if (!File.Exists("/bin/bash")) return;

        string[] values = ["", "x", new('x', 16_000), new('x', 16_001), new('é', 8_000), new('é', 8_001), "a\nb", "a\rb"];

        var script = await FunctionAsync("fits_a_line");
        var fits = Bash(script + "\nfor value in \"$@\"; do if fits_a_line \"$value\"; then echo yes; else echo no; fi; done", values).Split('\n');

        for (var i = 0; i < values.Length; i++)
            if (DockerVariableRules.WhyNot("PATH", values[i]) == null) fits[i].ShouldBe("yes", $"value {i} was let through as one on a line");

        values.Select(v => DockerVariableRules.WhyNot("PATH", v) == null).ShouldBe([true, true, true, false, true, false, false, false]);
    }

    private static async Task<string> FunctionAsync(string name)
    {
        var context = Context(Of(Dockerfile(), (PackageFactKeys.DockerfileExposePort, "8080")));

        context.PassesVariables = true;

        var script = ScriptOf(await new DockerfileRecipe().RenderAsync(context, CancellationToken.None));
        var start = script.IndexOf(name + "() {", StringComparison.Ordinal);

        return script[start..(script.IndexOf("\n}\n", start, StringComparison.Ordinal) + 3)];
    }

    private static string Bash(string script, string[] arguments)
    {
        var info = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true };

        foreach (var argument in (string[])["-c", script, "bash", .. arguments]) info.ArgumentList.Add(argument);

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();

        process.WaitForExit();

        return output;
    }
}
