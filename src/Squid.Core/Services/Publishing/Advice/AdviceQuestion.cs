using Squid.Core.Services.Assistant.Models;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>What is asked about: one stored version, named by its file as well.</summary>
internal sealed record AdviceQuestion(int FeedId, string PackageId, string Version, string Sha256, PackageFacts Facts);

/// <summary>The model that is asked, and how much it can hold.</summary>
internal sealed record AdviceModel(IModelClient Client, ModelConnection Connection, int ContextWindowTokens);

/// <summary>What whoever runs a question decides about every single call of the model.</summary>
internal interface IAdviceCalls
{
    /// <summary>Asked before anything is read and again right before every call: may this still be sent, and is the model still the one the person agreed to. Throws <c>AdviceFailedException</c>.</summary>
    Task<AdviceModel> AllowAsync(CancellationToken ct);

    /// <summary>After every call, so what was spent is known also when the question ends in the middle.</summary>
    Task SpentAsync(ModelUsage usage, CancellationToken ct);
}

/// <summary>A file a model was sent: its path, and how many bytes of it. Never its text.</summary>
internal sealed record AdviceFileSent(string Path, int Bytes);

internal sealed record AdviceAnswer(IReadOnlyList<PackageProposal> Proposals, IReadOnlyList<AdviceFileSent> Files)
{
    /// <summary>Of a failed publish only; null when the model gave none that holds.</summary>
    public FailureExplanation Explanation { get; init; }
}
