using System.Globalization;
using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.Publishing.Databases;

/// <summary>Backs up, restores and deletes a database on the server itself. It waits its turn behind a deployment there, so the two never meet. A server that does not answer is an answer too, not an exception.</summary>
public interface IDatabaseOnServer : IScopedDependency
{
    Task<DatabaseWorkResult> BackUpAsync(Machine machine, ServerVolume volume, string file, CancellationToken ct);

    /// <summary>What is there now is first written to the backup <paramref name="file"/>.</summary>
    Task<DatabaseWorkResult> RestoreAsync(Machine machine, ServerVolume volume, string from, string file, CancellationToken ct);

    /// <summary>With its backups, for good. One that is gone already is as good as deleted.</summary>
    Task<DatabaseWorkResult> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct);
}

/// <summary>How it ended. <see cref="Code"/> is null when it went well; <see cref="Backups"/> are the good ones on the server then, the oldest first.</summary>
public sealed record DatabaseWorkResult(string Code, string Detail = null, long? Size = null, bool IsMuchSmaller = false, bool IsSavedBefore = false, IReadOnlyList<string> Backups = null);

public sealed class DatabaseOnServer(ITargetScriptRunner scripts, IServiceMessageParser parser, AppDatabaseSetting setting) : IDatabaseOnServer
{
    private const string Shared = "DatabaseOnServer";
    private const string Verb = "databaseAnswer";
    private const int MaxDetailLength = 300;

    public Task<DatabaseWorkResult> BackUpAsync(Machine machine, ServerVolume volume, string file, CancellationToken ct) => RunAsync(machine, BackupScript(volume, file, setting), ct);

    public Task<DatabaseWorkResult> RestoreAsync(Machine machine, ServerVolume volume, string from, string file, CancellationToken ct) => RunAsync(machine, RestoreScript(volume, from, file, setting), ct);

    public Task<DatabaseWorkResult> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct) => RunAsync(machine, DeleteScript(volume), ct);

    internal static string BackupScript(ServerVolume volume, string file, AppDatabaseSetting setting) => RecipeScript.RenderAlone("DatabaseBackup", Values(volume, file, setting), Shared);

    internal static string RestoreScript(ServerVolume volume, string from, string file, AppDatabaseSetting setting)
    {
        var values = Values(volume, file, setting);

        values["FromB64"] = Base64(from);
        values["SteadySeconds"] = Number((int)setting.Steady.TotalSeconds);
        values["WaitSeconds"] = Number((int)setting.WaitForApp.TotalSeconds);

        return RecipeScript.RenderAlone("DatabaseRestore", values, Shared);
    }

    internal static string DeleteScript(ServerVolume volume) => RecipeScript.RenderAlone("DatabaseDelete", new Dictionary<string, string>(WhichOne(volume)) { ["HostName"] = AppDatabase.HostName });

    private static Dictionary<string, string> WhichOne(ServerVolume volume) => new()
    {
        ["ContainerB64"] = Base64(AppDatabase.ContainerOf(volume.Volume)),
        ["OwnerB64"] = Base64($"{volume.ProjectId}/{volume.EnvironmentId}")
    };

    private static Dictionary<string, string> Values(ServerVolume volume, string file, AppDatabaseSetting setting) => new(WhichOne(volume))
    {
        ["FileB64"] = Base64(file),
        ["Keep"] = Number(setting.BackupsKept),
        ["SpareKilobytes"] = Number(setting.SpareMegabytes * 1024)
    };

    private async Task<DatabaseWorkResult> RunAsync(Machine machine, string script, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(setting.Patience);

        try
        {
            return Read(await scripts.RunAsync(machine, script, ScriptSyntax.Bash, patience.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "The script for a database on server {MachineId} did not end", machine.Id);

            return patience.IsCancellationRequested ? new DatabaseWorkResult(AppDatabaseProblems.TookTooLong) : NoAnswer(ex.Message);
        }
    }

    // It went well only when the script says so and ended well.
    private DatabaseWorkResult Read(ScriptExecutionResult result)
    {
        var answer = parser.ParseMessages(result.LogLines ?? []).LastOrDefault(m => m.Verb == Verb);

        if (!result.Success || answer == null) return NoAnswer(result.BuildErrorSummary());

        if (answer.GetAttribute("state") == "done") return Done(answer);

        var code = answer.GetAttribute("code");

        return code != null && AppDatabaseProblems.All.Contains(code) ? new DatabaseWorkResult(code, RoomOf(answer) ?? UsersOf(answer)) : NoAnswer(null);
    }

    private static DatabaseWorkResult Done(ParsedServiceMessage answer) => new(
        null,
        Size: long.TryParse(answer.GetAttribute("size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null,
        IsMuchSmaller: answer.GetAttribute("smaller") == "1",
        IsSavedBefore: !string.IsNullOrEmpty(answer.GetAttribute("saved")),
        Backups: (answer.GetAttribute("backups") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries));

    private static string RoomOf(ParsedServiceMessage answer) => answer.GetAttribute("needed") is { Length: > 0 } needed ? $"{answer.GetAttribute("free")} MB are free, {needed} MB are needed" : null;

    private static string UsersOf(ParsedServiceMessage answer) => answer.GetAttribute("usedBy") is { Length: > 0 } users ? string.Join(", ", users.Split('\n', StringSplitOptions.RemoveEmptyEntries)) : null;

    private static DatabaseWorkResult NoAnswer(string reason) => new(AppDatabaseProblems.ServerDidNotAnswer, string.IsNullOrWhiteSpace(reason) ? null : reason.Length > MaxDetailLength ? reason[..MaxDetailLength] : reason);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
