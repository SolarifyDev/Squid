using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Recipes;

public class BuildPlanTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "BuildDockerfiles");

    // What installs a package manager, with all rights. A fixed text for each.
    private static readonly string[] Installs =
    [
        "RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; npm install -g --ignore-scripts --no-audit --no-fund --no-update-notifier pnpm@10.34.10",
        "RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; corepack enable yarn && corepack prepare yarn@1.22.22 --activate && chown -R node:node /usr/local/share/corepack",
        "RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; corepack enable yarn && corepack prepare yarn@4.12.0 --activate && chown -R node:node /usr/local/share/corepack"
    ];

    public static readonly Dictionary<string, BuildChoices> Recorded = new()
    {
        ["app-npm"] = new BuildChoices { HasLockFile = true, HasBuildScript = true, Start = AppStart.StartProdScript },
        ["app-npm-tsx-node22"] = new BuildChoices { Node = NodeRelease.Node22, Start = AppStart.StartScript, StartNeedsDevelopmentPackages = true },
        ["app-bun"] = new BuildChoices { PackageManager = BuildPackageManager.Bun, HasLockFile = true, HasBuildScript = true, Start = AppStart.ServerJs },
        ["app-pnpm"] = new BuildChoices { PackageManager = BuildPackageManager.Pnpm, HasLockFile = true, HasBuildScript = true, Start = AppStart.StartProdScript },
        ["app-pnpm-that-starts-with-it"] = new BuildChoices { PackageManager = BuildPackageManager.Pnpm, HasLockFile = true, HasBuildScript = true, Start = AppStart.StartScript, StartNeedsDevelopmentPackages = true },
        ["app-yarn-classic"] = new BuildChoices { PackageManager = BuildPackageManager.YarnClassic, HasLockFile = true, HasBuildScript = true, Start = AppStart.StartProdScript },
        ["app-yarn-that-starts-with-it"] = new BuildChoices { PackageManager = BuildPackageManager.Yarn, HasLockFile = true, HasBuildScript = true, Start = AppStart.StartScript, StartNeedsDevelopmentPackages = true },
        ["site-npm"] = new BuildChoices { Kind = BuildKind.Site, HasLockFile = true, HasBuildScript = true },
        ["site-bun"] = new BuildChoices { Kind = BuildKind.Site, PackageManager = BuildPackageManager.Bun, HasBuildScript = true }
    };

    public static TheoryData<string> Names() => new(Recorded.Keys);

    // A change here is a change of what every such app is built with. When it is meant, copy the .actual file over the recorded one.
    [Theory]
    [MemberData(nameof(Names))]
    public void TheDockerfile_IsTheRecordedOne(string name)
    {
        var actual = BuildDockerfile.Write(Recorded[name]);
        var recorded = Path.Combine(Folder, name + ".Dockerfile");

        if (!File.Exists(recorded) || Normalised(File.ReadAllText(recorded)) != actual)
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, name + ".actual"), actual);
        }

        File.Exists(recorded).ShouldBeTrue($"no recorded Dockerfile; what was written is in {Folder}/{name}.actual");
        actual.ShouldBe(Normalised(File.ReadAllText(recorded)), $"when the change is meant, copy {Folder}/{name}.actual over tests/Fixtures/BuildDockerfiles/{name}.Dockerfile");
    }

    [Fact]
    public void EveryChoice_GivesADockerfile_OfExactImagesThatRunsAsAnOrdinaryUser()
    {
        foreach (var choices in AllChoices())
        {
            var lines = BuildDockerfile.Write(choices).Split('\n');
            var images = lines.Where(l => l.StartsWith("FROM ") || l.StartsWith("COPY --from=oven")).Select(l => l.Split(' ')[1].Replace("--from=", "")).Distinct().Order().ToList();

            images.ShouldBe(BuildDockerfile.Images(choices).Order().ToList(), $"{choices}");
            images.ShouldAllBe(i => Regex.IsMatch(i, @":\d+\.\d+\.\d+$"));
            lines.Last(l => l.StartsWith("USER ")).ShouldBeOneOf("USER node", "USER 1000:1000");
            lines.Where(l => l.StartsWith("RUN ") && Regex.IsMatch(l, "npm (install|ci|run|prune)|bun |yarn (install|run|prune)")).ShouldAllBe(l => l.StartsWith("RUN { echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; "));
            lines.TakeWhile(l => l != "USER node").Where(l => !Installs.Contains(l)).ShouldNotContain(l => l.Contains("npm ") || l.Contains("yarn ") || l.Contains("bun run") || l.Contains("bun install"), "nothing of the project may run before the build gives up its rights");

            if (Array.FindIndex(lines, Installs.Contains) is >= 0 and var installs) installs.ShouldBeLessThan(Array.FindIndex(lines, l => l.StartsWith("COPY")), "it has all rights, so nothing of the project may be there yet");
        }
    }

    // Only enums and flags go in, so nothing a project says can change the text. A property of another type would open that way.
    [Fact]
    public void TheChoices_HoldNoText() => typeof(BuildChoices).GetProperties().ShouldAllBe(p => p.PropertyType.IsEnum || p.PropertyType == typeof(bool));

    // The part between the settings and what every container app shares, whichever files it is joined from. A change here rebuilds the process of every app Squid builds.
    [Theory]
    [InlineData("app-npm", "3efc9391fff4806ab491cdf3c5187473891003b8939feed75e1f333b7adcdd4d")]
    [InlineData("site-bun", "9f35f736487e1c0a76b1ef94017348dc0ebd70f3119d5047ef830460983c8b82")]
    public void TheBuildPartOfTheScript_IsThePinnedOne(string name, string pinned)
    {
        var script = RecipeFacts.ScriptOf(BuildPlan.Render(RecipeFacts.Context(RecipeFacts.Of()), NodeBuild.DraftOf(Recorded[name])));
        var afterIt = script.IndexOf("# ---- The port the app is to listen on") is > 0 and var port ? port - 1 : script.IndexOf("# ---- Safe replacement");
        var part = script[script.IndexOf("prepare_image() {")..afterIt];

        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(part))).ToLowerInvariant().ShouldBe(pinned);
    }

    [Fact]
    public void ThePlan_HoldsTheDockerfileOnlyEncoded_AndNothingLeftToFillIn()
    {
        var script = RecipeFacts.ScriptOf(BuildPlan.Render(RecipeFacts.Context(RecipeFacts.Of(RecipeFacts.Root("shop"))), NodeBuild.DraftOf(Recorded["site-npm"])));

        script.ShouldContain($"'{Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildDockerfile.Write(Recorded["site-npm"])))}'");
        script.ShouldNotContain("FROM node");
        script.ShouldNotMatch(@"docker\s+(\w+\s+)?prune");
        script.ShouldContain("BUILD_SUB_PATH='shop'\n");
        script.ShouldContain("CONTAINER_PORT=3000\n");
        script.ShouldContain("PUBLIC_PREFIXES='NEXT_PUBLIC_|NUXT_PUBLIC_|EXPO_PUBLIC_|REACT_APP_|VUE_APP_|GATSBY_|VITE_|PUBLIC_'\n");
    }

    [Theory]
    [InlineData(false, "NODE_TO_TELL=''\n")]
    [InlineData(true, "NODE_TO_TELL=22\n")]
    public void TheScript_NamesTheNodeVersion_OnlyWhenTheProjectAskedForAnother(bool isNotTheOneAsked, string line)
    {
        var choices = new BuildChoices { Node = NodeRelease.Node22, NodeIsNotTheOneAsked = isNotTheOneAsked };

        RecipeFacts.ScriptOf(BuildPlan.Render(RecipeFacts.Context(RecipeFacts.Of()), NodeBuild.DraftOf(choices))).ShouldContain(line);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAppsVariables_AreAskedForLikeInTheOtherRecipes(bool passes)
    {
        var context = RecipeFacts.Context(RecipeFacts.Of());

        context.PassesVariables = passes;

        var action = BuildPlan.Render(context, NodeBuild.DraftOf(new BuildChoices())).Steps[1].Actions[0];

        action.Properties.ContainsKey(Squid.Message.Constants.SpecialVariables.Action.ScriptVariablesFilePrefix).ShouldBe(passes);
        action.Properties["Squid.Action.Script.ScriptBody"].Contains("docker_run_app --env \"PORT=$CONTAINER_PORT\"").ShouldBe(passes);
    }

    [Theory]
    [InlineData(BuildKind.App, null, null, "3000", true)]
    [InlineData(BuildKind.App, "5000", null, "5000", true)]
    [InlineData(BuildKind.App, null, "8080", "3000", true)]
    [InlineData(BuildKind.Site, null, null, "3000", false)]
    [InlineData(BuildKind.Site, "5000", null, "3000", false)]
    public void OnlyAnApp_TakesAnotherPort_AndIsToldIt(BuildKind kind, string ofSquidYaml, string ofItsOwnDockerfile, string port, bool takesOne)
    {
        var facts = RecipeFacts.Of();

        if (ofSquidYaml != null) facts.Values[PackageFactKeys.SquidRunPort] = ofSquidYaml;
        if (ofItsOwnDockerfile != null) facts.Values[PackageFactKeys.DockerfileExposePort] = ofItsOwnDockerfile;

        var plan = BuildPlan.Render(RecipeFacts.Context(facts), NodeBuild.DraftOf(new BuildChoices { Kind = kind }));
        var script = RecipeFacts.ScriptOf(plan);

        script.ShouldContain($"\nCONTAINER_PORT={port}\n");
        plan.Inputs.Any(i => i.Name == PlanInputNames.ContainerPort).ShouldBe(takesOne);
        script.Contains("#{Squid.Publish.Input.containerPort").ShouldBe(takesOne);
        script.Contains("\nIMAGE_SETS_PORT=0\n").ShouldBe(takesOne, "the PORT in the image is Squid's own and must not win");
        script.ShouldNotMatch(@"\{\{\w+\}\}");
    }

    private static IEnumerable<BuildChoices> AllChoices() =>
        from kind in Enum.GetValues<BuildKind>()
        from node in Enum.GetValues<NodeRelease>()
        from manager in Enum.GetValues<BuildPackageManager>()
        from start in Enum.GetValues<AppStart>()
        from flags in Enumerable.Range(0, 8)
        select new BuildChoices { Kind = kind, Node = node, PackageManager = manager, Start = start, HasLockFile = (flags & 1) != 0, HasBuildScript = (flags & 2) != 0, StartNeedsDevelopmentPackages = (flags & 4) != 0 };

    private static string Normalised(string text) => text.Replace("\r\n", "\n");
}
