using System.Globalization;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Starts and removes, on the server itself, the web server that gives its apps https. It waits its turn behind a deployment there, so the two never meet. Never throws, but when it is cancelled.</summary>
public interface IHttpsProxyOnServer : IScopedDependency
{
    Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct);

    Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct);
}

/// <summary>How it ended: <see cref="ServerHttpsStates.On"/>, <see cref="ServerHttpsStates.Off"/>, or <see cref="ServerHttpsStates.Failed"/> with one of <see cref="ServerHttpsProblems"/>.</summary>
public sealed record HttpsProxyAnswer(string State, string Code = null, string Detail = null);

public sealed class HttpsProxyOnServer(ITargetScriptRunner scripts, IServiceMessageParser parser, HttpsProxySetting setting) : IHttpsProxyOnServer
{
    private const string Shared = "HttpsProxy";
    private const string Verb = "httpsAnswer";
    private const int MaxDetailLength = 300;

    public Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct) => RunAsync(machine, OnScript(machine.Id, baseDomain, setting), ServerHttpsStates.On, ct);

    public Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct) => RunAsync(machine, OffScript(machine.Id), ServerHttpsStates.Off, ct);

    internal static string OnScript(int machineId, string baseDomain, HttpsProxySetting setting) => RecipeScript.RenderAlone("HttpsProxyOn", new Dictionary<string, string>
    {
        ["OwnerB64"] = Base64(machineId),
        ["DomainB64"] = Base64(baseDomain),
        ["ImageB64"] = Base64(setting.Image),
        ["AuthorityB64"] = Base64(setting.Authority),
        ["TestAuthorityB64"] = Base64(setting.TestAuthority),
        ["CertificateSeconds"] = Number((int)setting.CertificatePatience.TotalSeconds),
        ["MemoryMegabytes"] = Number(setting.MemoryMegabytes)
    }, Shared);

    internal static string OffScript(int machineId) => RecipeScript.RenderAlone("HttpsProxyOff", new Dictionary<string, string> { ["OwnerB64"] = Base64(machineId) }, Shared);

    private async Task<HttpsProxyAnswer> RunAsync(Machine machine, string script, string wanted, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(setting.Patience);

        try
        {
            return Read(await scripts.RunAsync(machine, script, ScriptSyntax.Bash, patience.Token).ConfigureAwait(false), wanted);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Https of server {MachineId}: the script did not end", machine.Id);

            return NoAnswer(patience.IsCancellationRequested ? "It may be busy with a deployment." : ex.Message);
        }
    }

    // What was wanted counts only when the script says so and ended well.
    private HttpsProxyAnswer Read(ScriptExecutionResult result, string wanted)
    {
        var answer = parser.ParseMessages(result.LogLines ?? []).LastOrDefault(m => m.Verb == Verb);

        if (result.Success && answer?.GetAttribute("state") == wanted) return new HttpsProxyAnswer(wanted);

        var code = answer?.GetAttribute("code");

        return code != null && ServerHttpsProblems.All.Contains(code) ? Failed(code, answer.GetAttribute("detail")) : NoAnswer(result.BuildErrorSummary());
    }

    private static HttpsProxyAnswer NoAnswer(string reason) => Failed(ServerHttpsProblems.ServerDidNotAnswer, reason);

    private static HttpsProxyAnswer Failed(string code, string detail) => new(ServerHttpsStates.Failed, code, string.IsNullOrWhiteSpace(detail) ? null : detail.Length > MaxDetailLength ? detail[..MaxDetailLength] : detail);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Base64(object value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture)!));
}
