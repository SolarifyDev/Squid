using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Abstractions;
using Squid.Tentacle.ScriptExecution;

namespace Squid.Tentacle.Core;

/// <summary>
/// The adapter handed to the Halibut host for a backend that also implements <see cref="IScriptServiceV2"/>.
/// The host registers V2 only when the script service it receives implements it, so V1-only backends never
/// expose (or advertise) a V2 they cannot serve.
/// </summary>
public sealed class BackendScriptServiceV2Adapter : BackendScriptServiceAdapter, IScriptServiceV2, IScriptNews
{
    private readonly IScriptServiceV2 _v2;
    private readonly IScriptNews _news;

    public BackendScriptServiceV2Adapter(ITentacleScriptBackend backend, IScriptServiceV2 v2) : base(backend)
    {
        _v2 = v2;
        _news = backend as IScriptNews;
    }

    public ScriptStatusResponseV2 StartScript(StartScriptCommandV2 command) => _v2.StartScript(command);

    public ScriptStatusResponseV2 GetStatus(ScriptStatusRequestV2 request) => _v2.GetStatus(request);

    public ScriptStatusResponseV2 CancelScript(CancelScriptCommandV2 command) => _v2.CancelScript(command);

    public CompleteScriptResponseV2 CompleteScript(CompleteScriptCommandV2 command) => _v2.CompleteScript(command);

    public bool CanTellNews(ScriptTicket ticket) => _news != null && _news.CanTellNews(ticket);

    public bool HasNews(ScriptTicket ticket, long lastLogSequence) => _news != null && _news.HasNews(ticket, lastLogSequence);
}
