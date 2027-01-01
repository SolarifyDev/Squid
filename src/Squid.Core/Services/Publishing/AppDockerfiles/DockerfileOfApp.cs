using System.Text.Encodings.Web;
using System.Text.Json;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>The Dockerfile an app was given, as it is kept in the step that runs the app, and so with every release.</summary>
internal static class DockerfileOfApp
{
    public const string Field = "dockerfile";

    // Only a few characters are escaped, so that the property is about as long as the text.
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The text for the property. A deployment puts variables into every property, wherever it finds <c>#{</c>: written so, it is the same JSON and nothing is ever put in, no secret either.</summary>
    public static string Write(string text) => JsonSerializer.Serialize(text, Options).Replace("#", "\\u0023");

    /// <summary>Null when it is no text: somebody wrote something else there.</summary>
    public static string TryRead(string property)
    {
        try
        {
            return string.IsNullOrEmpty(property) ? null : JsonSerializer.Deserialize<string>(property);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Null: the release was made without one.</summary>
    public static string Of(DeploymentProcessSnapshotDataDto process)
    {
        return process.StepSnapshots.Where(s => !s.IsDisabled).SelectMany(s => s.ActionSnapshots).Where(a => !a.IsDisabled).Select(a => TryRead(a.Properties.GetValueOrDefault(SpecialVariables.Publishing.AppDockerfile))).FirstOrDefault(t => !string.IsNullOrEmpty(t));
    }

    /// <summary>Keeps the text in the last step, the one that runs the app, whichever recipe made it: one that has no use for it must not lose it.</summary>
    public static void Keep(DeploymentPlan plan, AppDockerfile dockerfile)
    {
        if (dockerfile != null) plan.Steps[^1].Actions[^1].Properties[SpecialVariables.Publishing.AppDockerfile] = Write(dockerfile.Text);
    }

    /// <summary>The app, as it was last published, builds the Dockerfile it was given whenever its project brings none.</summary>
    public static bool IsBuiltBy(PublishedProjectMarker app) => app is { Recipe: DockerfileRecipe.RecipeKind } && !string.IsNullOrEmpty(app.DockerfileSha256);

    /// <summary>Everything that keeps the text from being taken, each with its line. None of it repeats a word of the text.</summary>
    public static RecipeInputInvalidException Refused(IReadOnlyList<AppDockerfileProblem> problems)
    {
        return Refused(string.Join(' ', problems.Select(p => p.Line == null ? $"{p.Problem} {p.Instead}" : $"Line {p.Line}: {p.Problem} {p.Instead}")));
    }

    public static RecipeInputInvalidException Refused(string reason) => new(Field, reason);
}
