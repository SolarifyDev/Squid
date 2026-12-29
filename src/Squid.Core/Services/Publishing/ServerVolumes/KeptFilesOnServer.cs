using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>Asks the server itself about one volume with kept files, and deletes it there. It waits its turn behind a deployment on that server, so the two never meet.</summary>
public interface IKeptFilesOnServer : IScopedDependency
{
    Task<KeptFilesAnswer> LookAsync(Machine machine, ServerVolume volume, CancellationToken ct);

    Task<KeptFilesAnswer> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct);
}

/// <summary>What the server said. <see cref="Size"/> is in Docker's words, empty when it did not say.</summary>
public sealed record KeptFilesAnswer(string State, string Size, IReadOnlyList<string> UsedBy)
{
    public const string Present = "present";
    public const string Missing = "missing";
    public const string Used = "used";
    public const string Deleted = "deleted";

    /// <summary>A volume of that name whose labels do not say that it is this app's.</summary>
    public const string Foreign = "foreign";
}

public sealed class KeptFilesOnServer(ITargetScriptRunner scripts, IServiceMessageParser parser) : IKeptFilesOnServer
{
    public const string Template = "KeptFilesOnServer";

    // A person waits for the answer, and what stands before Squid often gives up after a minute.
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(50);

    private const string Verb = "keptFilesAnswer";

    private static readonly HashSet<string> States = [KeptFilesAnswer.Present, KeptFilesAnswer.Missing, KeptFilesAnswer.Used, KeptFilesAnswer.Deleted, KeptFilesAnswer.Foreign];

    public Task<KeptFilesAnswer> LookAsync(Machine machine, ServerVolume volume, CancellationToken ct) => AskAsync(machine, volume, delete: false, ct);

    public Task<KeptFilesAnswer> DeleteAsync(Machine machine, ServerVolume volume, CancellationToken ct) => AskAsync(machine, volume, delete: true, ct);

    internal static string Script(ServerVolume volume, bool delete) => RecipeScript.RenderAlone(Template, new Dictionary<string, string>
    {
        ["Delete"] = delete ? "1" : "0",
        ["VolumeB64"] = Base64(volume.Volume),
        ["OwnerB64"] = Base64($"{volume.ProjectId}/{volume.EnvironmentId}")
    });

    private async Task<KeptFilesAnswer> AskAsync(Machine machine, ServerVolume volume, bool delete, CancellationToken ct)
    {
        var result = await RunAsync(machine, volume, delete, ct).ConfigureAwait(false);
        var answer = result.Success ? parser.ParseMessages(result.LogLines).LastOrDefault(m => m.Verb == Verb) : null;
        var state = answer?.GetAttribute("state");

        if (state == null || !States.Contains(state)) throw new KeptFilesServerException(machine.Name, result.BuildErrorSummary(), delete);

        return new KeptFilesAnswer(state, answer.GetAttribute("size") ?? string.Empty, (answer.GetAttribute("usedBy") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<ScriptExecutionResult> RunAsync(Machine machine, ServerVolume volume, bool delete, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(Patience);

        try
        {
            return await scripts.RunAsync(machine, Script(volume, delete), ScriptSyntax.Bash, patience.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new KeptFilesServerException(machine.Name, patience.IsCancellationRequested ? "it did not answer in time. It may be busy with a deployment; try again later" : ex.Message, delete);
        }
    }

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
