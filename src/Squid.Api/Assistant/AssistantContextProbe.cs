using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Spaces;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant;

/// <summary>
/// <see cref="IAssistantContextProbe"/> through <see cref="IAssistantToolExecutor"/>: the person pressing Test, in the first space they are a member of, reads <c>squid_get_context</c> exactly as a conversation's tool call would. A failure of the
/// read is a result with a sentence of its own, never an exception and never the text of one.
/// </summary>
public sealed class AssistantContextProbe(ICurrentUser currentUser, ISpaceService spaces, ISpaceMembershipResolver membership, IAssistantToolExecutor executor) : IAssistantContextProbe
{
    private const int MaxReasonChars = 300;

    public async Task<ContextProbeResult> ReadAsync(CancellationToken ct)
    {
        if (currentUser.Id is not { } userId) return Failure("The test must be run by a signed-in person.");

        var spaceId = await FirstMemberSpaceAsync(userId, ct).ConfigureAwait(false);

        if (spaceId == null) return Failure("You are not a member of any space, so there was nothing to read.");

        return await RunAsync(userId, spaceId.Value, ct).ConfigureAwait(false);
    }

    private async Task<int?> FirstMemberSpaceAsync(int userId, CancellationToken ct)
    {
        var all = await spaces.GetAllAsync(ct).ConfigureAwait(false);
        var member = await membership.GetMemberSpaceIdsAsync(userId, all.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);

        return all.Select(s => s.Id).OrderBy(id => id).Where(member.Contains).Select(id => (int?)id).FirstOrDefault();
    }

    private async Task<ContextProbeResult> RunAsync(int userId, int spaceId, CancellationToken ct)
    {
        try
        {
            var result = await executor.ExecuteAsync(new AssistantToolCall(userId, spaceId, McpTools.GetContext, null), ct).ConfigureAwait(false);

            return result.IsError ? Failure($"The context tool answered with an error: {Shorten(result.Text)}") : new ContextProbeResult(true, result.Text, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "The assistant's context check could not run the tool as user {UserId} in space {SpaceId}", userId, spaceId);

            return Failure("The assistant could not run its context tool as you.");
        }
    }

    private static ContextProbeResult Failure(string reason) => new(false, null, reason);

    private static string Shorten(string text) => text == null || text.Length <= MaxReasonChars ? text : text[..MaxReasonChars] + "…";
}

public static class AssistantContextProbeRegistration
{
    public static IServiceCollection AddSquidAssistantContextProbe(this IServiceCollection services) => services.AddScoped<IAssistantContextProbe, AssistantContextProbe>();
}
