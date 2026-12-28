using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// How a container recipe hands the app its variables: the run step asks the deployment for them as a private file, and the script gives them to <c>docker run</c>.
/// An app that has none gets the script and the step it always had, so its process is not rebuilt.
/// </summary>
public static class AppVariables
{
    private const string Template = "AppVariables";

    /// <summary>The script parts to add for this app: none when it has no variables.</summary>
    public static string[] ScriptParts(RecipeRenderContext context) => context.PassesVariables ? [Template] : [];

    /// <summary>Fills in the placeholders of a template that starts its container with <c>{{DockerRun}}</c>.</summary>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values)
    {
        values["DockerRun"] = context.PassesVariables ? "docker_run_app" : "docker run";
        values["VariablesFile"] = ScriptVariablesFile.FileName;
        values["ReservedNames"] = DockerVariableRules.ReservedCasePattern;
    }

    /// <summary>Has the plan's last step, the one that runs the script, ask the deployment for the variables file.</summary>
    public static DeploymentPlan AskFor(RecipeRenderContext context, DeploymentPlan plan)
    {
        if (context.PassesVariables) plan.Steps[^1].Actions[0].Properties[SpecialVariables.Action.ScriptVariablesFilePrefix] = AppVariableNames.Prefix;

        return plan;
    }
}
