using Squid.Core.Services.Identity;
using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// How long one call may wait for work to end. The in-product assistant's call runs in the server and waits as long as the work needs. Anyone else, and the assistant's own call when a harness on a person's computer makes it over HTTP
/// (its proxy and the harness cut a call off), is bound by the HTTP request and waits as long as it asked to.
/// </summary>
public static class CallTimeLimit
{
    public static TimeSpan UntilDone(IRequestProvenanceAccessor provenance, IAssistantRunAccessor assistantRun, TimeSpan inServer, TimeSpan asked)
        => provenance?.Current.Origin == CallerOrigin.Assistant && assistantRun?.HttpBound != true ? inServer : asked;
}
