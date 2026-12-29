using Squid.Message.Attributes;
using Squid.Message.Enums.Publishing;

namespace Squid.Message.Models.Publishing;

/// <summary>What would be sent to an AI about the failed publish of an app, to whom, and what it answered.</summary>
public class FailureAdviceDto
{
    /// <summary>Whether somebody may ask now: a model is set up and switched on, the space lets AI agents in, and there is a <see cref="Text"/> to send.</summary>
    public bool Available { get; set; }

    /// <summary>The server the text would be sent to, to be shown before anybody asks; null when no model can be asked.</summary>
    public string Provider { get; set; }

    public string Model { get; set; }

    /// <summary>
    /// All that is sent about this app and its failure, cleaned of the values of its variables: plain text a person reads before they ask. Beside it go only Squid's own words, which say nothing of the app. Null when no model can be
    /// asked; null with a <see cref="Provider"/> when the output cannot be shown safely, and then it is not sent either. Left null in the answer to asking and to cancelling.
    /// </summary>
    [NotLogged]
    public string Text { get; set; }

    /// <summary>Of exactly that text in UTF-8, in hexadecimal. Asking gives it back.</summary>
    public string TextSha256 { get; set; }

    /// <summary>The question asked last about this publish; null, like all that follows, when nobody asked.</summary>
    public int? Id { get; set; }

    public PackageAdviceStatus? Status { get; set; }

    /// <summary>Why it failed (<see cref="PackageAdviceResultCodes"/>); null otherwise.</summary>
    public string ResultCode { get; set; }

    [NotLogged]
    public FailureExplanation Explanation { get; set; }

    /// <summary>Of a port, a page or a variable. Each names a line of the output, and no file.</summary>
    [NotLogged]
    public List<PackageProposal> Proposals { get; set; } = [];

    public DateTimeOffset? CreatedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}

/// <summary>Why an AI thinks the publish failed. It may be wrong: a person reads it, and nothing is done with it.</summary>
public sealed record FailureExplanation
{
    /// <summary>The AI's words: plain text of one line, to be shown as such.</summary>
    public string Text { get; init; }

    /// <summary>The line of the output it rests on, from 1, as the shown text numbers them.</summary>
    public int Line { get; init; }

    /// <summary>What stands on that line, with secrets hidden.</summary>
    public string Quote { get; init; }
}
