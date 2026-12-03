using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>An operation of a plan cannot be previewed as sent (unknown or unplannable operation, malformed body, missing route value, bad reference…); <see cref="Issues"/> say why, under stable codes.</summary>
public sealed class PlanOperationRejectedException : InvalidOperationException
{
    public PlanOperationRejectedException(string code, string message) : this([new PlanIssueDto { Code = code, Message = message }])
    {
    }

    public PlanOperationRejectedException(IReadOnlyList<PlanIssueDto> issues) : base(issues[0].Message)
    {
        Issues = issues;
    }

    public IReadOnlyList<PlanIssueDto> Issues { get; }
}
