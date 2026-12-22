using Squid.Message.Contracts.Tentacle;

namespace Squid.Tentacle.ScriptExecution;

/// <summary>
/// Tells cheaply, without reading a log, whether a status call would have something new to say. For a backend whose log can be read again
/// from any line: a server that stops waiting never sees the answer, so the same lines must still be there for the next call.
/// </summary>
public interface IScriptNews
{
    /// <summary>Whether this ticket's news can be told at all. False for a script the backend does not hold in memory; its status is answered at once.</summary>
    bool CanTellNews(ScriptTicket ticket);

    /// <summary>Whether there is output from <paramref name="lastLogSequence"/> on, or the script has ended.</summary>
    bool HasNews(ScriptTicket ticket, long lastLogSequence);
}
