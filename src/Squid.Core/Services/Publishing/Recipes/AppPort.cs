using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// Tells an app the port it is to listen on, in <c>PORT</c>: one built from its own Dockerfile when its project, or the Dockerfile it was given, names that variable and its image does not set it, and one Squid writes the Dockerfile for always.
/// Any other app keeps the script it always had.
/// </summary>
public static class AppPort
{
    /// <summary>The script part for an app that is always told its port. For any other, <see cref="ScriptParts"/> says whether it is needed.</summary>
    public const string Template = "AppPort";

    /// <summary>The script parts to add for this app: none when its project does not name PORT.</summary>
    public static string[] ScriptParts(RecipeRenderContext context) => IsNamed(context) ? [Template] : [];

    /// <summary>Puts the port in front of what already runs the container, so it comes after <see cref="AppVariables.AddValues"/>. The template says with <c>{{LookForPort}}</c> where the image is built.</summary>
    /// <param name="image">The image of the app, or of its public part, as the script writes it.</param>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values, string image)
    {
        values["LookForPort"] = string.Empty;

        if (!IsNamed(context)) return;

        // Until the image was asked it counts as one that sets it.
        AddValues(values, imageSetsPort: "1");

        values["LookForPort"] = $"\n  look_for_port_of_image \"{image}\"";
    }

    /// <summary>As <see cref="AddValues(RecipeRenderContext, Dictionary{string, string}, string)"/>, for an image Squid wrote the Dockerfile of: the PORT in it is Squid's own, so another port replaces it.</summary>
    public static void AddValuesForSquidsImage(Dictionary<string, string> values) => AddValues(values, imageSetsPort: "0");

    private static void AddValues(Dictionary<string, string> values, string imageSetsPort)
    {
        values["ImageSetsPort"] = imageSetsPort;
        values["RunWithoutPort"] = values["DockerRun"];
        values["DockerRun"] = "docker_run_with_port";
    }

    private static bool IsNamed(RecipeRenderContext context) => context.Facts.Is(PackageFactKeys.PortNamed) || AppDockerfilePlan.IsUsed(context) && PortInspector.IsNamedIn(context.Dockerfile.Text);
}
