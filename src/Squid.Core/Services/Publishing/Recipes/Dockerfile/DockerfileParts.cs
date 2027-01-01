using System.Globalization;
using System.Text;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Dockerfile;

/// <summary>The plan of an app that runs as several parts, each built from a Dockerfile of the package, or that had parts and is one program now.</summary>
internal static class DockerfileParts
{
    private const string Template = "DockerfileParts";
    private const string DockerfileName = "Dockerfile";

    /// <summary>What a command's word is written as when it is empty: Base64 has no such character.</summary>
    private const string EmptyWord = "-";

    // Its script is that for parts, so that it takes the others away.
    private static readonly AppPart TheWholeApp = new() { Name = "app", Public = true };

    public static DeploymentPlan Render(RecipeRenderContext context, RecipeDeclaration declaration, string runStepName)
    {
        if (context.KeepsFiles)
            throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, "a folder cannot be kept yet for an app that has or had several parts. Leave it out, or publish the app as a new one with one part");

        var parts = context.Parts.Count == 0 ? [TheWholeApp] : context.Parts;

        foreach (var part in parts) EnsureCanBeBuilt(part, context);

        var values = ContainerAppPlan.CommonValues(context, PublicPart(parts).HealthPath ?? ContainerAppPlan.HealthPath(context.Facts), PortOf(context));

        values["ContainerPortInputB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.ContainerPort);
        values["BuildSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, null));
        values["DeploymentIdB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Deployment.Id);
        values["ReleaseVersionB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Release.Number);
        values["Parts"] = string.Join('\n', parts.Select(AddPart).Append($"PUBLIC_PART={parts.ToList().FindIndex(p => p.Public).ToString(CultureInfo.InvariantCulture)}"));

        AppVariables.AddValues(context, values);
        AppPort.AddValues(context, values, "${PART_IMAGES[$PUBLIC_PART]}");

        var plan = ContainerAppPlan.Build(context, declaration, runStepName, RecipeScript.RenderParts(Template, values, [.. AppVariables.ScriptParts(context), .. AppPort.ScriptParts(context)]));

        plan.Steps[^1].Actions[0].Properties[PartsJson.Property] = PartsJson.Write(context.Parts);

        return AppVariables.AskFor(context, plan);
    }

    private static AppPart PublicPart(IEnumerable<AppPart> parts) => parts.First(p => p.Public);

    private static int PortOf(RecipeRenderContext context)
    {
        if (context.Parts.Count == 0) return DockerfileRecipe.ResolveContainerPort(context);

        var part = PublicPart(context.Parts);

        if (part.Port is { } port) return port;
        if (DockerfileRecipe.GivesPort(context)) return DockerfileRecipe.UnknownPort;

        throw AppPartRules.Refused($"the part '{part.Name}' is public and has no port. Give it the port it listens on");
    }

    private static void EnsureCanBeBuilt(AppPart part, RecipeRenderContext context)
    {
        var dockerfile = DockerfileOf(part);

        // Only a file with such a name is known to be missing. Of any other, and of a package stored before the names were kept, the script says it before it changes anything.
        if (context.Facts.Dockerfiles is { } known && dockerfile.Contains(DockerfileName, StringComparison.OrdinalIgnoreCase) && !known.Contains(dockerfile, StringComparer.Ordinal))
            throw AppPartRules.Refused(context.Parts.Count == 0
                ? $"the project has no {dockerfile} at its top, which an app with one program is built from. Add it, or give the app's parts"
                : $"the Dockerfile of the part '{part.Name}', {dockerfile}, is not in this version of the project. Add it, change the parts, or give an empty list to publish the app as one program");

        if (part.Command != null && CommandWords.Of(part.Command) == null)
            throw AppPartRules.Refused($"'command' of the part '{part.Name}' has a quote that is not closed");
    }

    private static string DockerfileOf(AppPart part) => part.Dockerfile ?? (FolderOf(part) is { Length: > 0 } folder ? $"{folder}/{DockerfileName}" : DockerfileName);

    private static string FolderOf(AppPart part) => part.Folder is null or FileMarkerInspector.RootFolder ? string.Empty : part.Folder;

    private static string AddPart(AppPart part)
    {
        var words = part.Command == null ? [] : CommandWords.Of(part.Command).Select(w => w.Length == 0 ? EmptyWord : Encode(w));

        return $"add_part {ShellQuote.Literal(AppPartRules.Field, part.Name)} '{Encode(DockerfileOf(part))}' '{Encode(FolderOf(part))}' '{Encode(part.Stage)}' '{string.Join(' ', words)}'";
    }

    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? string.Empty));
}
