using System.Globalization;
using System.Text;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>The plan that builds a project without a Dockerfile on the person's own Docker host, with the Dockerfile Squid writes for these choices, and runs it like every other container app.</summary>
public static class BuildPlan
{
    public const string RunStepName = "Build and run";
    public const int BuildTimeoutSeconds = 20 * 60;

    /// <summary>With less free memory (swap included) or disk space no measured build worked: the smallest site needed between 150 and 200 MB of memory, larger apps up to 1700. It is the lowest need and not a comfortable one, so no server is refused that would have managed.</summary>
    public const int LeastFreeMemoryMegabytes = 150;
    public const int LeastFreeDiskMegabytes = 300;

    private const string Template = "Build";

    /// <summary>Builds an image from a Dockerfile text and a folder beside it. The template before it sets the settings and defines <c>prepare_image</c> and <c>open_build_folder</c>.</summary>
    private const string ImageTemplate = "BuildImage";

    /// <summary>What the container recipes declare, and that the app gets its variables.</summary>
    public static RecipeDeclaration Declaration { get; } = new()
    {
        ActionTypes = ContainerAppPlan.Declaration.ActionTypes,
        TargetKinds = ContainerAppPlan.Declaration.TargetKinds,
        Inputs = [.. ContainerAppPlan.Declaration.Inputs, ContainerAppPlan.KeepFolderInput()],
        PassesVariables = true,
        ChangesOnlyWhenNamed = true,
        Builds = true
    };

    public static DeploymentPlan Render(RecipeRenderContext context, BuildChoices choices)
    {
        var values = ContainerAppPlan.CommonValues(context, ContainerAppPlan.HealthPath(context.Facts), BuildDockerfile.Port);

        values["BuildSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, null));
        values["ReleaseVersionB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Release.Number);
        values["DockerfileB64"] = $"'{Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildDockerfile.Write(choices)))}'";
        values["PublicPrefixes"] = $"'{string.Join('|', VariableRules.BuildTimePrefixes)}'";
        values["NodeToTell"] = choices.NodeIsNotTheOneAsked ? Number((int)choices.Node) : "''";
        values["BuildTimeoutSeconds"] = Number(BuildTimeoutSeconds);
        values["LeastFreeMemoryMegabytes"] = Number(LeastFreeMemoryMegabytes);
        values["LeastFreeDiskMegabytes"] = Number(LeastFreeDiskMegabytes);

        AppVariables.AddValues(context, values);
        KeptFiles.AddValues(context, values);

        var plan = ContainerAppPlan.Build(context, Declaration, RunStepName, KeptFiles.Render(Template, context, values, [ImageTemplate, .. AppVariables.ScriptParts(context)]));

        return AppVariables.AskFor(context, plan);
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
