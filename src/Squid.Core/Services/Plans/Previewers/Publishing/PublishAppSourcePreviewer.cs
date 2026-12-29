using System.Text.Json;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Common.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.Publishing;

/// <summary>
/// Which commit of which repository would be published, and where: what a person approves. Without a commit, or with another one than the repository is at, the plan is blocked and says the commit to send. The files are read only when the
/// plan is applied, so what they need from a person is refused there. The stamp holds the address and the environment, not the commit: the apply compares that itself, and names the new one.
/// </summary>
public sealed class PublishAppSourcePreviewer(IAppSourcePublisher sources) : OperationPreviewer<PublishAppSourceCommand>, IOperationStateStamper
{
    private static readonly JsonSerializerOptions RichOptions = new(JsonSerializerDefaults.Web);

    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(PublishAppSourceCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        try
        {
            var found = await sources.PreviewAsync(command, ct).ConfigureAwait(false);

            preview.Rich = JsonSerializer.SerializeToElement(found, RichOptions);
            preview.Details.AddRange(DetailsOf(found));

            if (BlockerOf(command.SeenCommit, found.Commit) is { } blocker) preview.Blockers.Add(blocker);

            return found.EnvironmentId is { } environmentId ? [environmentId] : [];
        }
        catch (Exception ex) when (ex is AppSourcePublishRefusedException or IResourceNotFoundException or PermissionDeniedException)
        {
            preview.Blockers.Add(PlanIssues.Single(ex));

            return [];
        }
    }

    public Task<string> StampAsync(object message, IReadOnlyList<PlanReferenceSite> references, CancellationToken ct) => sources.StampAsync((PublishAppSourceCommand)message, ct);

    private static PlanIssueDto BlockerOf(string seen, string now)
    {
        if (string.IsNullOrEmpty(seen)) return Issue(AppSourcePublishRefusedException.CommitNeeded, $"Say which commit to publish: the repository is at {now} now. Send that as {AppSourcePublishRefusedException.CommitField}.");

        return string.Equals(seen, now, StringComparison.OrdinalIgnoreCase) ? null : Issue(AppSourcePublishRefusedException.CommitMoved, $"The repository is at commit {now} now, not at {seen}. To publish that one, send it as {AppSourcePublishRefusedException.CommitField}.");
    }

    private static PlanIssueDto Issue(string code, string message) => new() { Code = code, Field = AppSourcePublishRefusedException.CommitField, Message = message };

    public static IEnumerable<string> DetailsOf(AppSourcePreview found)
    {
        yield return $"Publish commit {V(found.Commit)} of {PersonText.LongValue(found.Repository)} as a new version of the app \"{V(found.AppName)}\" (#{found.ProjectId})";
        yield return $"From {V(found.Reference)}{(found.Folder == null ? string.Empty : $", only the folder {PersonText.LongValue(found.Folder)}")}";

        if (found.UsesAccessToken) yield return "Read it with the access token Squid keeps for this app";

        if (found.EnvironmentId is { } id) yield return $"Deploy it to {V(found.EnvironmentName)} (#{id}), where the app runs now";
    }

    private static string V(string value) => PersonText.Value(value);
}
