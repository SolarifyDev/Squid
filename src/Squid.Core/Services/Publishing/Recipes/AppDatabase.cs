using System.Globalization;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// The database Squid makes for an app on its server: a step of its own before the one that runs the app, and the app starts on the Docker network they share. An app that has none in any environment gets the
/// script and the steps it always had, so its process is not rebuilt.
/// </summary>
public static class AppDatabase
{
    public const string StepName = "Database";

    /// <summary>What the app calls it by, on the network only the two of them are on.</summary>
    public const string HostName = "squid-database";

    /// <summary>The app's account and its database have the same name.</summary>
    public const string Account = "app";

    /// <summary>The PostgreSQL a new database is made with. One that is there stays with the version it was made with.</summary>
    public const int Version = 17;

    public const int MemoryMegabytes = 512;

    /// <summary>After it was stopped hard, it first reads again what it had not written yet.</summary>
    public const int ReadySeconds = 120;

    /// <summary>Docker ends a container by force after this, ten seconds if nothing is said.</summary>
    public const int StopSeconds = 120;

    /// <summary>What the step is given in its private file.</summary>
    public const string PasswordPrefix = "Squid.Publish.Database.";

    public const string PasswordVariable = PasswordPrefix + "Password";

    /// <summary>The volume that has to be on the server, given to each target as its deployment runs.</summary>
    public const string KnownVariable = "Squid.Publish.DatabaseVolume";

    /// <summary>The server that has the app's database, when Squid knows of none on this one.</summary>
    public const string ElsewhereVariable = "Squid.Publish.DatabaseElsewhere";

    private const string Template = "Database";
    private const string JoinTemplate = "JoinDatabase";

    private static readonly string InputB64 = ContainerAppPlan.OptionalInputB64(PlanInputNames.Database);

    /// <summary>The script parts to add for this app: none when it has no database.</summary>
    public static string[] ScriptParts(RecipeRenderContext context) => context.HasDatabase ? [JoinTemplate] : [];

    /// <summary>Fills in the placeholders of a template that starts its container with <c>{{DockerRun}}</c>.</summary>
    public static void AddValues(RecipeRenderContext context, Dictionary<string, string> values)
    {
        if (!context.HasDatabase) return;

        values["DatabaseB64"] = InputB64;

        // The parts of an app are on the network already; an app that is down to one is told to stay on it.
        if (context.Parts != null)
        {
            values["JoinNetwork"] = $"\n\nDATABASE=\"\"\nread_optional_squid_var DATABASE \"the kind of database\" {InputB64}\nif [ -n \"$DATABASE\" ]; then NETWORKED=1; fi";
            return;
        }

        values["RunWithoutDatabase"] = values["DockerRun"];
        values["DockerRun"] = "docker_run_with_database";
    }

    /// <summary>Puts the database's step before the one that runs the app.</summary>
    public static DeploymentPlan AddStep(RecipeRenderContext context, DeploymentPlan plan)
    {
        if (context.HasDatabase) plan.Steps.Insert(plan.Steps.Count - 1, ContainerAppPlan.ScriptStep(context, StepName, Script(context.PackageId), PasswordPrefix));

        return plan;
    }

    /// <summary>The volume the script puts the database's files in.</summary>
    public static string VolumeOf(string packageId, int projectId, int environmentId) => $"{ContainerAppPlan.ContainerNameBase(packageId)}-p{projectId}-e{environmentId}-database-data";

    /// <summary>The container that has this volume.</summary>
    public static string ContainerOf(string volume) => volume[..^"-data".Length];

    internal static string Script(string packageId, int version = Version)
    {
        return RecipeScript.RenderAlone(Template, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VariablesFile"] = ScriptVariablesFile.FileName,
            ["PasswordVariable"] = PasswordVariable,
            ["DatabaseB64"] = InputB64,
            ["KnownVolumeB64"] = ContainerAppPlan.OptionalVariableB64(KnownVariable),
            ["ElsewhereB64"] = ContainerAppPlan.OptionalVariableB64(ElsewhereVariable),
            ["ServerNameB64"] = ContainerAppPlan.OptionalVariableB64(KeptFiles.ServerVariable),
            ["ProjectIdB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Project.Id),
            ["EnvironmentIdB64"] = ContainerAppPlan.VariableB64(SpecialVariables.Environment.Id),
            ["ContainerNameBase"] = ShellQuote.Literal("packageId", ContainerAppPlan.ContainerNameBase(packageId)),
            ["HostName"] = HostName,
            ["Version"] = Number(version),
            ["MemoryMegabytes"] = Number(MemoryMegabytes),
            ["ReadySeconds"] = Number(ReadySeconds),
            ["StopSeconds"] = Number(StopSeconds)
        });
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
