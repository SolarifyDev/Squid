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
    private const string PartTemplate = "PartVariables";

    /// <summary>The start both kinds of names have. An older server knows only one prefix, so a step that asked for two would get none of them after a downgrade.</summary>
    private const string CommonPrefix = "Squid.Publish.";

    /// <summary>The script parts to add for this app: none when it has no variables.</summary>
    public static string[] ScriptParts(RecipeRenderContext context) => !context.PassesVariables ? [] : context.Parts == null ? [Template] : [Template, PartTemplate];

    /// <summary>Fills in the placeholders of a template that starts its container with <c>{{DockerRun}}</c>.</summary>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values)
    {
        values["DockerRun"] = context.PassesVariables ? "docker_run_app" : "docker run";
        values["VariablesFile"] = ScriptVariablesFile.FileName;
        values["ReservedNames"] = DockerVariableRules.ReservedCasePattern;
        values["ReadVariables"] = context.Parts == null ? "read_app_variables" : "ALL_VARIABLES=\"$APP_VARIABLES\"";
        values["LoadVariables"] = context.PassesVariables ? "load_variables_of" : ":";
    }

    /// <summary>Has the plan's last step, the one that runs the script, ask the deployment for the variables file.</summary>
    public static DeploymentPlan AskFor(RecipeRenderContext context, DeploymentPlan plan)
    {
        if (context.PassesVariables) plan.Steps[^1].Actions[0].Properties[SpecialVariables.Action.ScriptVariablesFilePrefix] = context.Parts == null ? AppVariableNames.Prefix : CommonPrefix;

        return plan;
    }
}
