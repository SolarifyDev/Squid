using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Dockerfile;

/// <summary>Builds the Dockerfile the package carries on the target and runs the image, the port the app listens on coming from <c>squid.yaml</c> or the Dockerfile's first <c>EXPOSE</c>.</summary>
public sealed class DockerfileRecipe : IDeployRecipe
{
    public const string RecipeKind = "dockerfile";
    public const int FitsScore = 80;

    private const string RunStepName = "Build and run";
    private const string Template = "Dockerfile";
    internal const int UnknownPort = 0;
    
    public string Kind => RecipeKind;

    public RecipeDeclaration Declaration { get; } = new()
    {
        ActionTypes = ContainerAppPlan.Declaration.ActionTypes,
        TargetKinds = ContainerAppPlan.Declaration.TargetKinds,
        Inputs = [.. ContainerAppPlan.Declaration.Inputs, ContainerPortInput()],
        PassesVariables = true,
        RunsParts = true
    };

    public RecipeMatch Match(PackageFacts facts)
    {
        if (!facts.Is(PackageFactKeys.MarkerDockerfile)) return new RecipeMatch { Reasons = ["The package has no Dockerfile"] };

        return new RecipeMatch { Score = FitsScore, Reasons = ["The package has a Dockerfile"] };
    }

    public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct)
    {
        if (context.Parts != null) return Task.FromResult(DockerfileParts.Render(context, Declaration, RunStepName));
        if (AppDockerfilePlan.IsUsed(context)) return Task.FromResult(AppDockerfilePlan.Render(context, Declaration, RunStepName));

        var values = ContainerAppPlan.CommonValues(context, ContainerAppPlan.HealthPath(context.Facts), ResolveContainerPort(context));

        values["ContainerPortInputB64"] = ContainerAppPlan.OptionalInputB64(PlanInputNames.ContainerPort);
        values["BuildSubPath"] = ShellQuote.Literal("archive.root", ContainerAppPlan.SubPath(context.Facts, null));
        values["ReleaseVersionB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Release.Number);

        AppVariables.AddValues(context, values);
        AppPort.AddValues(context, values, "$IMAGE");
        AppDockerfilePlan.AddUnused(context, values);

        var plan = ContainerAppPlan.Build(context, Declaration, RunStepName, RecipeScript.Render(Template, values, [.. AppVariables.ScriptParts(context), .. AppPort.ScriptParts(context), .. AppDockerfilePlan.UnusedParts(context)]));

        plan.Build = AppDockerfilePlan.Describe(context);

        return Task.FromResult(AppVariables.AskFor(context, plan));
    }

    // The port the package declares. When it declares none the request has to give one, which the script reads at deploy time; the process then holds no port at all.
    internal static int ResolveContainerPort(RecipeRenderContext context)
    {
        if (ContainerAppPlan.DeclaredPort(context.Facts) is { } declared) return declared;

        if (GivesPort(context)) return UnknownPort;

        throw new RecipeInputInvalidException(PlanInputNames.ContainerPort, "the Dockerfile has no EXPOSE and squid.yaml has no run.port, so the port the app listens on is unknown. Give it as this input, or add 'run: { port: ... }' to squid.yaml or an EXPOSE to the Dockerfile");
    }

    internal static bool GivesPort(RecipeRenderContext context) => context.GivenInputs.Any(i => string.Equals(i.Key, PlanInputNames.ContainerPort, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(i.Value));

    private static PlanInput ContainerPortInput() => new() { Name = PlanInputNames.ContainerPort, Description = "Optional: the port the app listens on inside its container; empty uses run.port in squid.yaml, else the Dockerfile's EXPOSE. Needed when neither says.", Type = PlanInputType.TcpPort, Optional = true };
}
