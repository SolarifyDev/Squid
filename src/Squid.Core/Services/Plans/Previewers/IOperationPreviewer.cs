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
