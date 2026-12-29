using System.Globalization;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// How a container recipe keeps the folder an app writes to: the script is given the steps that take its files from version to version. An app that keeps nothing gets the script it always had, so its
/// process is not rebuilt.
/// </summary>
public static class KeptFiles
{
    /// <summary>A larger folder is not copied while the app is offline.</summary>
    public const int LimitMegabytes = 1024;

    /// <summary>What Squid knows to be on the server, given to each target as its deployment runs: a line "folder volume" for every one.</summary>
    public const string KnownVariable = "Squid.Publish.KeptFiles";

    /// <summary>What Squid knows to be on other servers while it knows of none on this one: a line "folder name-of-the-server" for every one.</summary>
    public const string ElsewhereVariable = "Squid.Publish.KeptFilesElsewhere";

    /// <summary>What the server is called in Squid, for whoever reads what the script says.</summary>
    public const string ServerVariable = "Squid.Publish.KeptFilesServer";

    private const string Template = "KeepFiles";

    /// <summary>Fills in the placeholders of a template that starts its container with <c>{{DockerRun}}</c>. Comes after everything else that wraps it.</summary>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values)
    {
        if (!context.KeepsFiles) return;

        values["RunWithoutFiles"] = values["DockerRun"];
        values["DockerRun"] = "docker_run_keeping";
        values["KeepFolderB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.KeepFolder);
        values["KnownFilesB64"] = ContainerAppPlan.OptionalVariableB64(KnownVariable);
        values["FilesElsewhereB64"] = ContainerAppPlan.OptionalVariableB64(ElsewhereVariable);
        values["ServerNameB64"] = ContainerAppPlan.OptionalVariableB64(ServerVariable);
        values["KeepLimitMegabytes"] = LimitMegabytes.ToString(CultureInfo.InvariantCulture);
        values["TakeFilesOver"] = "\n  take_files_over\n";
        values["SettleFiles"] = "\n  settle_files";
    }

    public static string Render(string recipeTemplate, RecipeRenderContext context, IReadOnlyDictionary<string, string> values, params string[] parts)
    {
        return context.KeepsFiles ? RecipeScript.RenderKeeping(recipeTemplate, values, [.. parts, Template]) : RecipeScript.Render(recipeTemplate, values, parts);
    }
}
