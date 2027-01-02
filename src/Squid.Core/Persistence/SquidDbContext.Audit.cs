using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Events;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.Core.Persistence;

/// <summary>
/// Generic document-audit emission — the second of the two central, generic emission points
/// for the Event history (the other being the deployment lifecycle handler). Any persisted
/// entity registered in <see cref="IAuditDocumentRegistry"/> produces a
/// DocumentCreated/Modified/Deleted event on save, with no per-entity or per-handler code.
///
/// <para>Changes are captured before the real save and the audit rows are written in a
/// second save afterwards (so server-generated ids on inserts are populated). Required deletion events are saved with the delete. Other audit
/// writes are best-effort: a failure is logged and swallowed so it can never roll back or
/// fail the originating document change. The actor comes from the same ICurrentUser the
/// context already uses and the provenance from the same accessor EventService reads, so a
/// portal/API edit is attributed to the editing user and the credential and client it used.</para>
/// </summary>
public partial class SquidDbContext : IDocumentChangeAnnotator
{
    private readonly Dictionary<object, IReadOnlyList<DocumentFieldChange>> _documentChanges = new(ReferenceEqualityComparer.Instance);

    private readonly Dictionary<object, IReadOnlyList<DocumentFieldChange>> _requiredDeletionAudits = new(ReferenceEqualityComparer.Instance);

    public void RequireDeletionAudit(object document, IReadOnlyList<DocumentFieldChange> changes)
    {
        if (_auditDocuments == null || !_auditDocuments.TryDescribe(document, out _, out _))
            throw new InvalidOperationException("A required deletion audit cannot be recorded for this document.");

        _requiredDeletionAudits[document] = changes;
    }

    public void Annotate(object document, IReadOnlyList<DocumentFieldChange> changes) => _documentChanges[document] = changes;

    private List<(object Entity, EventCategory Category)> CaptureDocumentAudits()
    {
        var captures = new List<(object, EventCategory)>();

        if (_auditDocuments == null) return captures;

        foreach (var entry in ChangeTracker.Entries())
        {
            var category = ToDocumentCategory(entry.State);

            if (category == null) continue;
            if (!_auditDocuments.TryDescribe(entry.Entity, out _, out _)) continue;

            if (category == EventCategory.DocumentDeleted && _requiredDeletionAudits.ContainsKey(entry.Entity))
                continue;

            captures.Add((entry.Entity, category.Value));
        }

        // Deleted documents already have ids. Stage these events before the first save, outside the best-effort path.
        foreach (var (document, changes) in _requiredDeletionAudits)
        {
            if (Entry(document).State != EntityState.Deleted || !_auditDocuments.TryDescribe(document, out var type, out var keys))
                throw new InvalidOperationException("A required deletion audit has no matching document deletion.");

            var request = BuildRequest(EventCategory.DocumentDeleted, type, keys, changes);
            Set<Event>().Add(EventFactory.Build(request, _currentUser, _provenance?.Current ?? RequestProvenance.Server));
        }
        _requiredDeletionAudits.Clear();

        return captures;
    }

    private async Task EmitDocumentAuditsAsync(List<(object Entity, EventCategory Category)> captures, CancellationToken ct)
    {
        if (captures.Count == 0) return;

        var events = BuildAuditEvents(captures);

        if (events.Count == 0) return;

        var transaction = Database.CurrentTransaction;
        var useSavepoint = transaction is { SupportsSavepoints: true };
        var savepointName = useSavepoint ? $"squid_doc_audit_{Guid.NewGuid():N}" : null;
        var savepointCreated = false;

        try
        {
            if (useSavepoint)
            {
                await transaction.CreateSavepointAsync(savepointName, ct).ConfigureAwait(false);
                savepointCreated = true;
            }

            await Set<Event>().AddRangeAsync(events, ct).ConfigureAwait(false);
            await base.SaveChangesAsync(ct).ConfigureAwait(false);

            if (savepointCreated)
            {
                await transaction.ReleaseSavepointAsync(savepointName, ct).ConfigureAwait(false);
                savepointCreated = false;
            }
        }
        catch (Exception ex)
        {
            DetachAll(events);

            if (savepointCreated)
                await RollbackAuditSavepointQuietlyAsync(transaction, savepointName).ConfigureAwait(false);

            Log.Warning(ex, "[Audit] Failed to persist {Count} document audit event(s); the originating change was already committed", events.Count);
        }
    }

    private static async Task RollbackAuditSavepointQuietlyAsync(IDbContextTransaction transaction, string savepointName)
    {
        try
        {
            await transaction.RollbackToSavepointAsync(savepointName, CancellationToken.None).ConfigureAwait(false);
            await transaction.ReleaseSavepointAsync(savepointName, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackEx)
        {
            Log.Warning(rollbackEx, "[Audit] Failed to roll back audit savepoint {SavepointName}", savepointName);
        }
    }

    private List<Event> BuildAuditEvents(List<(object Entity, EventCategory Category)> captures)
    {
        var events = new List<Event>(captures.Count);
        var provenance = _provenance?.Current ?? RequestProvenance.Server;

        foreach (var (entity, category) in captures)
        {
            // Re-describe AFTER the save so insert-generated ids are populated on the entity.
            if (!_auditDocuments.TryDescribe(entity, out var documentType, out var keys)) continue;

            events.Add(EventFactory.Build(BuildRequest(category, documentType, keys, TakeChanges(entity)), _currentUser, provenance));
        }

        return events;
    }

    private IReadOnlyList<DocumentFieldChange> TakeChanges(object entity) => _documentChanges.Remove(entity, out var changes) ? changes : null;

    private static RecordEventRequest BuildRequest(EventCategory category, string documentType, AuditDocumentKeys keys, IReadOnlyList<DocumentFieldChange> changes) => new()
    {
        Category = category,
        SpaceId = keys.SpaceId,
        ProjectId = keys.ProjectId,
        ReleaseId = keys.ReleaseId,
        EnvironmentId = keys.EnvironmentId,
        MachineId = keys.MachineId,
        DocumentId = keys.DocumentId,
        References = new DocumentEventReferences
        {
            DocumentType = documentType,
            DocumentId = keys.DocumentId,
            ProjectId = keys.IncludeProjectIdInReferences ? keys.ProjectId : null,
            Name = keys.Name,
            Changes = changes
        }
    };

    private void DetachAll(IEnumerable<Event> events)
    {
        foreach (var @event in events)
            Entry(@event).State = EntityState.Detached;
    }

    private static EventCategory? ToDocumentCategory(EntityState state) => state switch
    {
        EntityState.Added => EventCategory.DocumentCreated,
        EntityState.Modified => EventCategory.DocumentModified,
        EntityState.Deleted => EventCategory.DocumentDeleted,
        _ => null
    };
}
