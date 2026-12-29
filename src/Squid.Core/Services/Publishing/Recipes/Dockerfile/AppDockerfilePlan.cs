using System.Globalization;
using System.Text;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Recipes.Build;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Dockerfile;

/// <summary>The plan that builds a project with the Dockerfile its app was given, the way a project without one is built. A Dockerfile the project brings goes first, and is built as it always was.</summary>
internal static class AppDockerfilePlan
{
    private const string Template = "AppDockerfile";
    private const string ImageTemplate = "BuildImage";
    private const string UnusedTemplate = "AppDockerfileUnused";

    public static bool IsUsed(RecipeRenderContext context) => context.Dockerfile != null && !BringsItsOwn(context);

    private static bool BringsItsOwn(RecipeRenderContext context) => context.Facts.Is(PackageFactKeys.MarkerDockerfile);

    public static DeploymentPlan Render(RecipeRenderContext context, RecipeDeclaration declaration, string runStepName)
    {
        var values = ContainerAppPlan.CommonValues(context, ContainerAppPlan.HealthPath(context.Facts), ResolveContainerPort(context));

        values["ContainerPortInputB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.ContainerPort);
        values["BuildSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, null));
        values["ReleaseVersionB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Release.Number);
        values["BuildAgainB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.BuildAgain);
        values["DockerfileB64"] = $"'{Convert.ToBase64String(Encoding.UTF8.GetBytes(context.Dockerfile.Text))}'";
        values["DockerfileSha256"] = context.Dockerfile.Sha256;
        values["PublicPrefixes"] = $"'{string.Join('|', VariableRules.BuildTimePrefixes)}'";
        values["BuildTimeoutSeconds"] = Number(BuildPlan.BuildTimeoutSeconds);
        values["LeastFreeMemoryMegabytes"] = Number(BuildPlan.LeastFreeMemoryMegabytes);
        values["LeastFreeDiskMegabytes"] = Number(BuildPlan.LeastFreeDiskMegabytes);
        values["AlsoReported"] = $" dockerfile app dockerfileSha256 {context.Dockerfile.Sha256}";

        AppVariables.AddValues(context, values);
        AppPort.AddValues(context, values, "$IMAGE");

        var plan = ContainerAppPlan.Build(context, declaration, runStepName, RecipeScript.Render(Template, values, [ImageTemplate, .. AppVariables.ScriptParts(context), .. AppPort.ScriptParts(context)]));

        plan.Build = Describe(context);

        return AppVariables.AskFor(context, plan);
    }

    /// <summary>Null for an app that was given none.</summary>
    public static BuildDescription Describe(RecipeRenderContext context) => context.Dockerfile is not { } given ? null : new BuildDescription
    {
        Kind = BuildDescriptionKinds.Dockerfile,
        Dockerfile = given.Text,
        DockerfileSha256 = given.Sha256,
        UsesOwnDockerfile = BringsItsOwn(context),
        StartsAsItsImageDoes = given.StartsAsItsImageDoes
    };

    /// <summary>What the script of a project with a Dockerfile of its own gets besides, so that its run says which of the two is built. An app that was given none keeps the script it always had.</summary>
    public static string[] UnusedParts(RecipeRenderContext context) => context.Dockerfile == null ? [] : [UnusedTemplate];

    public static void AddUnused(RecipeRenderContext context, Dictionary<string, string> values)
    {
        if (context.Dockerfile == null) return;

        values["DockerfileSha256"] = context.Dockerfile.Sha256;
        values["AlsoReported"] = " dockerfile project";
    }

    // As with a Dockerfile of the project, but a text with several ports does not take the first: nobody has seen that one work yet.
    private static int ResolveContainerPort(RecipeRenderContext context)
    {
        if (ContainerAppPlan.DeclaredPort(context.Facts) is { } declared) return declared;

        var ports = context.Dockerfile.Ports.Distinct().ToList();

        if (ports.Count == 1) return ports[0];
        if (DockerfileRecipe.GivesPort(context)) return DockerfileRecipe.UnknownPort;

        throw new RecipeInputInvalidException(PlanInputNames.ContainerPort, ports.Count == 0
            ? "the Dockerfile the app was given has no EXPOSE and squid.yaml has no run.port, so the port the app listens on is unknown. Give it as this input, or add an EXPOSE to the Dockerfile"
            : $"the Dockerfile the app was given names more than one port: {string.Join(", ", ports)}. Give the one people open as this input");
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
