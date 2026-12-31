using Squid.Message.Models.Events;

namespace Squid.Core.Services.Events;

/// <summary>
/// Lets the service that edits an audited document say which fields it changed. The generic document-audit path in
/// <c>SquidDbContext</c> (which implements this, one per scope) attaches the list to that document's DocumentModified
/// event on the next save. The service knows what a field means (a secret inside an encrypted JSON column, say), which
/// the change tracker cannot see, so the description comes from it.
/// </summary>
public interface IDocumentChangeAnnotator
{
    /// <summary>Include the deletion event in the document save itself. A failed audit must abort the delete.</summary>
    void RequireDeletionAudit(object document, IReadOnlyList<DocumentFieldChange> changes);

    void Annotate(object document, IReadOnlyList<DocumentFieldChange> changes);
}
