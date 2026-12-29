using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Starts and removes, on the server itself, the web server that gives its apps https. It waits its turn behind a deployment there, so the two never meet. A server that does not answer is an answer too, not an exception.</summary>
public interface IHttpsProxyOnServer : IScopedDependency
{
    Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct);

    Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct);

    /// <summary>Lets these names lead to these apps, and no others.</summary>
    Task<HttpsAppsAnswer> ApplyAppsAsync(Machine machine, HttpsApps apps, CancellationToken ct);
}

/// <summary>The apps with a name under the domain, and the name whose certificate is waited for: null for none. A server that was told a list with a higher <paramref name="Revision"/> keeps that one.</summary>
public sealed record HttpsApps(string Domain, long Revision, IReadOnlyList<HttpsApp> Apps, string WaitFor);

/// <summary>What an app is called on the network of the web server, its container, and its name.</summary>
public sealed record HttpsApp(string Alias, string Container, string Host);

/// <summary>One of <see cref="AppHttpsStates"/>, and why it failed, or will: <see cref="AppHttpsProblems"/> or <see cref="ServerHttpsProblems"/>.</summary>
public sealed record HttpsAppState(string State, string Code = null);

/// <summary>How it went as a whole, and what the server said of each name.</summary>
public sealed record HttpsAppsAnswer(HttpsProxyAnswer Server, IReadOnlyDictionary<string, HttpsAppState> Apps);

/// <summary>How it ended: <see cref="ServerHttpsStates.On"/>, <see cref="ServerHttpsStates.Off"/>, or <see cref="ServerHttpsStates.Failed"/> with one of <see cref="ServerHttpsProblems"/>. On can have one too: what did not work while it stayed on.</summary>
public sealed record HttpsProxyAnswer(string State, string Code = null, string Detail = null)
{
    /// <summary>The image the web server runs, when the script looked at it.</summary>
    public string Image { get; init; }
}

public sealed class HttpsProxyOnServer(ITargetScriptRunner scripts, IServiceMessageParser parser, IInstallation installation, HttpsProxySetting setting, TimeProvider time = null) : IHttpsProxyOnServer
{
    private const string Shared = "HttpsProxy";
    private const string Verb = "httpsAnswer";
    private const string AppVerb = "httpsApp";
    private const string CertificateVerb = "httpsCertificate";
    private const int MaxDetailLength = 300;

    public async Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct) => (await RunAsync(machine, owner => OnScript(owner, baseDomain, setting), ServerHttpsStates.On, setting.Patience, ct).ConfigureAwait(false)).Server;

    public async Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct) => (await RunAsync(machine, OffScript, ServerHttpsStates.Off, setting.Patience, ct).ConfigureAwait(false)).Server;

    public Task<HttpsAppsAnswer> ApplyAppsAsync(Machine machine, HttpsApps apps, CancellationToken ct) => RunAsync(machine, owner => AppsScript(owner, apps, setting), ServerHttpsStates.On, setting.AppPatience, ct);

    internal static string OnScript(string owner, string baseDomain, HttpsProxySetting setting) => RecipeScript.RenderAlone("HttpsProxyOn", new Dictionary<string, string>
    {
        ["OwnerB64"] = Base64(owner),
        ["DomainB64"] = Base64(baseDomain),
        ["ImageB64"] = Base64(setting.Image),
        ["AuthorityB64"] = Base64(setting.Authority),
        ["TestAuthorityB64"] = Base64(setting.TestAuthority),
        ["CertificateSeconds"] = Number((int)setting.CertificatePatience.TotalSeconds),
        ["MemoryMegabytes"] = Number(setting.MemoryMegabytes)
    }, Shared);

    internal static string OffScript(string owner) => RecipeScript.RenderAlone("HttpsProxyOff", new Dictionary<string, string> { ["OwnerB64"] = Base64(owner) }, Shared);

    internal static string AppsScript(string owner, HttpsApps apps, HttpsProxySetting setting) => RecipeScript.RenderAlone("HttpsApps", new Dictionary<string, string>
    {
        ["OwnerB64"] = Base64(owner),
        ["DomainB64"] = Base64(apps.Domain),
        ["Revision"] = apps.Revision.ToString(CultureInfo.InvariantCulture),
        ["AppCount"] = Number(apps.Apps.Count),
        ["AppsB64"] = Optional(string.Join('\n', apps.Apps.Select(a => $"{a.Alias} {a.Container} {a.Host}"))),
        ["WaitForB64"] = Optional(apps.WaitFor),
        ["CertificateSeconds"] = Number((int)setting.CertificatePatience.TotalSeconds),
        ["WaitSeconds"] = Number((int)setting.VisitorPatience.TotalSeconds)
    }, Shared);

    private async Task<HttpsAppsAnswer> RunAsync(Machine machine, Func<string, string> script, string wanted, TimeSpan limit, CancellationToken ct)
    {
        // Two installations can have a server under the same number.
        var owner = $"{await installation.GetIdAsync(ct).ConfigureAwait(false)}/{machine.Id}";

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(limit);

        try
        {
            var result = await scripts.RunAsync(machine, script(owner), ScriptSyntax.Bash, patience.Token).ConfigureAwait(false);

            return new HttpsAppsAnswer(Read(result, wanted), ReadApps(result));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "Https of server {MachineId}: the script did not end", machine.Id);

            return new HttpsAppsAnswer(NoAnswer(patience.IsCancellationRequested ? "It may be busy with a deployment." : ex.Message), new Dictionary<string, HttpsAppState>());
        }
    }

    // What was wanted counts only when the script says so and ended well.
    private HttpsProxyAnswer Read(ScriptExecutionResult result, string wanted)
    {
        var answer = parser.ParseMessages(result.LogLines ?? []).LastOrDefault(m => m.Verb == Verb);

        var known = Failed(answer?.GetAttribute("code"), answer?.GetAttribute("detail"));

        if (known.Code != null && !ServerHttpsProblems.All.Contains(known.Code)) known = null;

        if (result.Success && answer?.GetAttribute("state") == wanted) return new HttpsProxyAnswer(wanted, known?.Code, known?.Detail) { Image = NullWhenEmpty(answer.GetAttribute("image")) };

        return known?.Code != null ? known : NoAnswer(result.BuildErrorSummary());
    }

    // Of a name the last word counts. A state or a reason nobody knows is not believed.
    private Dictionary<string, HttpsAppState> ReadApps(ScriptExecutionResult result)
    {
        var said = new Dictionary<string, HttpsAppState>(StringComparer.Ordinal);
        var messages = parser.ParseMessages(result.LogLines ?? []).ToList();
        var ending = messages.Where(m => m.Verb == CertificateVerb && EndsSoon(m.GetAttribute("certificate"))).Select(m => m.GetAttribute("name")).ToHashSet(StringComparer.Ordinal);

        foreach (var message in messages.Where(m => m.Verb == AppVerb))
            if (message.GetAttribute("name") is { Length: > 0 } name && StateOf(message.GetAttribute("state"), message.GetAttribute("code")) is { } state) said[name] = state.State == AppHttpsStates.Ready && ending.Contains(name) ? state with { Code = AppHttpsProblems.CertificateEnding } : state;

        return said;
    }

    // A share of its time, not a number of days: how long they last gets shorter from year to year. One that cannot be read says nothing.
    private bool EndsSoon(string pem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            var (from, to) = (certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime());

            return to - (time ?? TimeProvider.System).GetUtcNow().UtcDateTime < (to - from) / 4;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private static HttpsAppState StateOf(string state, string code) => state switch
    {
        AppHttpsStates.Ready or AppHttpsStates.Waiting => new HttpsAppState(state),
        AppHttpsStates.Failed => new HttpsAppState(state, code == AppHttpsProblems.AppNotThere || ServerHttpsProblems.All.Contains(code ?? string.Empty) ? code : ServerHttpsProblems.Unknown),
        _ => null
    };

    private static HttpsProxyAnswer NoAnswer(string reason) => Failed(ServerHttpsProblems.ServerDidNotAnswer, reason);

    private static string NullWhenEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static HttpsProxyAnswer Failed(string code, string detail) => new(ServerHttpsStates.Failed, code, string.IsNullOrWhiteSpace(detail) ? null : detail.Length > MaxDetailLength ? detail[..MaxDetailLength] : detail);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Optional(string value) => string.IsNullOrEmpty(value) ? "''" : Base64(value);

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
