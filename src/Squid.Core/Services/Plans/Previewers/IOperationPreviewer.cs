using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers;

/// <summary>
/// The read-only checks of one kind of command that the pipeline cannot run because they live in its service (a deployment's lifecycle,
/// targets and steps; a variable set's scope references and version). The plan service calls it after the dry-run step stopped the command
/// right before its handler, so space, authorization and validation already passed. It adds blockers and rich content to the preview, writes
/// nothing, and answers the environments the command touches that its <c>[ResourceScope]</c> declarations do not name (a variable's
/// environment scope), so the plan service reports a protected one among them like any other. A command without a previewer keeps the generic preview.
/// </summary>
public interface IOperationPreviewer : IScopedDependency
{
    Type MessageType { get; }

    Task<IReadOnlyCollection<int>> PreviewAsync(object message, PlanOperationPreviewDto preview, CancellationToken ct);
}

/// <summary>The previewer of <typeparamref name="TCommand"/>; one per command type.</summary>
public abstract class OperationPreviewer<TCommand> : IOperationPreviewer where TCommand : ICommand
{
    public Type MessageType => typeof(TCommand);

    public Task<IReadOnlyCollection<int>> PreviewAsync(object message, PlanOperationPreviewDto preview, CancellationToken ct) => PreviewCommandAsync((TCommand)message, preview, ct);

    protected abstract Task<IReadOnlyCollection<int>> PreviewCommandAsync(TCommand command, PlanOperationPreviewDto preview, CancellationToken ct);
}

/// <summary>
/// A previewer whose command depends on state no <c>[ResourceScope]</c> names (publishing finds its project by a marker, reuses a release, picks targets): it
/// stamps what it found, the plan's state fingerprint includes the stamp, and the apply stamps it again, so a change to any of it after the preview (and
/// after a person confirmed it) makes the apply refuse as drifted. A stamp never leaves the server. <paramref name="references"/> are the fields an earlier
/// operation of the plan fills: they hold placeholders at the preview and when the apply stamps, so a stamper treats them as not known yet.
/// </summary>
public interface IOperationStateStamper
{
    Task<string> StampAsync(object message, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct);
}
