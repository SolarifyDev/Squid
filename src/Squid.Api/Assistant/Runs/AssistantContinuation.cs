namespace Squid.Api.Assistant.Runs;

/// <summary>What a run says to a model whose answer the output limit cut off, and when it stops asking.</summary>
public static class AssistantContinuation
{
    /// <summary>Sent as the last message of the request that continues a cut-off answer, and never saved: it is the server's, not something the person wrote.</summary>
    public const string Prompt = "Your answer was cut off by the output length limit. Continue exactly where it stopped, without repeating anything and without a preface.";

    /// <summary>How many cut-offs in a row that add no text end the run.</summary>
    public const int MaxFruitless = 2;
}
