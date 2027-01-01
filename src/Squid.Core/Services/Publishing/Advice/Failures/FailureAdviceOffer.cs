using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>Adds "ask the AI" to what helps with a failed publish, where a model can be asked. One read or two, so only for one app or one run, and never in a list.</summary>
public interface IFailureAdviceOffer : IScopedDependency
{
    /// <summary>Does nothing, and reads nothing, where there is no help, no deployment, or a reason an AI is not asked about.</summary>
    Task OfferAsync(PublishHelpDto help, string code, int? taskId, int spaceId, CancellationToken ct);
}

internal sealed class FailureAdviceOffer(IPackageAdviceGate gate) : IFailureAdviceOffer
{
    public async Task OfferAsync(PublishHelpDto help, string code, int? taskId, int spaceId, CancellationToken ct)
    {
        if (help == null || taskId == null || !PublishHelp.MayAskAi(code)) return;

        if (await gate.FindReceiverAsync(spaceId, ct).ConfigureAwait(false) != null) PublishHelp.OfferAi(help);
    }
}
