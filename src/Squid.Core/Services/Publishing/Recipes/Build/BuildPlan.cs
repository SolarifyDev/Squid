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

    /// <summary>The port every app and site built by Squid listens on inside its container.</summary>
    public const int Port = 3000;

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
        Inputs = ContainerAppPlan.Declaration.Inputs,
        InputsOfSome = [ContainerPortInput()],
        PassesVariables = true,
        ChangesOnlyWhenNamed = true,
        Builds = true
    };

    public static DeploymentPlan Render(RecipeRenderContext context, BuildDraft draft)
    {
        // The web server of a site always listens on the same port, so there is nothing to choose. The EXPOSE of a Dockerfile the project has is not of the one Squid writes.
        var port = draft.TakesPort ? ContainerAppPlan.RunPort(context.Facts) ?? Port : Port;
        var values = ContainerAppPlan.CommonValues(context, ContainerAppPlan.HealthPath(context.Facts), port);

        values["ContainerPortInputB64"] = draft.TakesPort ? ContainerAppPlan.OptionalInputB64(PlanInputNames.ContainerPort) : "''";
        values["BuildSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, null));
        values["ReleaseVersionB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Release.Number);
        values["BuildAgainB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.BuildAgain);
        values["DockerfileB64"] = $"'{Convert.ToBase64String(Encoding.UTF8.GetBytes(draft.Dockerfile))}'";
        values["ProjectFile"] = $"'{draft.ProjectFile}'";
        values["LeftOutB64"] = $"'{Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\n', draft.LeftOut)))}'";
        values["RefusesLoginsOfPackages"] = draft.RefusesLoginsOfPackages ? "yes" : "''";
        values["PublicPrefixes"] = $"'{string.Join('|', VariableRules.BuildTimePrefixes)}'";
        values["NodeToTell"] = draft.NodeToTell is { } node ? Number(node) : "''";
        values["BuildTimeoutSeconds"] = Number(BuildTimeoutSeconds);
        values["LeastFreeMemoryMegabytes"] = Number(LeastFreeMemoryMegabytes);
        values["LeastFreeDiskMegabytes"] = Number(LeastFreeDiskMegabytes);

        AppVariables.AddValues(context, values);

        if (draft.TakesPort) AppPort.AddValuesForSquidsImage(values);

        string[] portPart = draft.TakesPort ? [AppPort.Template] : [];
        var plan = ContainerAppPlan.Build(context, Declaration, RunStepName, RecipeScript.Render(Template, values, [ImageTemplate, .. AppVariables.ScriptParts(context), .. portPart]));

        if (draft.TakesPort) plan.Inputs.AddRange(Declaration.InputsOfSome);

        return AppVariables.AskFor(context, plan);
    }

    private static PlanInput ContainerPortInput() => new() { Name = PlanInputNames.ContainerPort, Description = $"Optional: the port the app listens on inside its container, which it is told in PORT; empty uses run.port in squid.yaml, else {Port}. Needed when the app always listens on another one.", Type = PlanInputType.TcpPort, Optional = true };

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
