namespace Squid.Message.Enums.AiAgents;

/// <summary>Whether the current call comes from an AI agent, and through which entry. Decided by the server, never declared by the caller. Stored as <c>smallint</c> in <c>event.origin</c>; the values are persisted, never renumber.</summary>
public enum CallerOrigin : short
{
    /// <summary>Not an AI agent: a person, CI, an install bootstrap key, or the server itself.</summary>
    None = 0,

    /// <summary>Authenticated with an API key of kind AiAgent.</summary>
    AiAgentKey = 1,

    /// <summary>Came in through the MCP endpoint, whatever credential it carried.</summary>
    Mcp = 2,

    /// <summary>Executed by the in-product assistant on behalf of the signed-in user.</summary>
    Assistant = 3
}
