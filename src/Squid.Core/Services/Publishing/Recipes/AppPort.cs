using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>Tells an app built from its own Dockerfile the port it is to listen on, in <c>PORT</c>, when its project, or the Dockerfile it was given, names that variable and its image does not set it. Any other app keeps the script it always had.</summary>
public static class AppPort
{
    private const string Template = "AppPort";

    /// <summary>The script parts to add for this app: none when its project does not name PORT.</summary>
    public static string[] ScriptParts(RecipeRenderContext context) => IsNamed(context) ? [Template] : [];

    /// <summary>Puts the port in front of what already runs the container, so it comes after <see cref="AppVariables.AddValues"/>. The template says with <c>{{LookForPort}}</c> where the image is built.</summary>
    /// <param name="image">The image of the app, or of its public part, as the script writes it.</param>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values, string image)
    {
        values["LookForPort"] = string.Empty;

        if (!IsNamed(context)) return;

        values["LookForPort"] = $"\n  look_for_port_of_image \"{image}\"";
        values["RunWithoutPort"] = values["DockerRun"];
        values["DockerRun"] = "docker_run_with_port";
    }

    private static bool IsNamed(RecipeRenderContext context) => context.Facts.Is(PackageFactKeys.PortNamed) || AppDockerfilePlan.IsUsed(context) && PortInspector.IsNamedIn(context.Dockerfile.Text);
}
