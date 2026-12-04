using FluentValidation;
using Squid.Core.Services.AiAgents;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Validators.AiAgents;

/// <summary>The kind, when given, is one the search knows: <c>read</c>, <c>change</c> or <c>any</c>.</summary>
public class SearchOperationsRequestValidator : FluentMessageValidator<SearchOperationsRequest>
{
    private static readonly string[] Kinds = [AgentOperationFacts.ReadKind, AgentOperationFacts.ChangeKind, SearchOperationsRequest.AnyKind];

    public SearchOperationsRequestValidator()
    {
        RuleFor(r => r.Kind).Must(k => string.IsNullOrEmpty(k) || Kinds.Contains(k)).WithMessage($"Kind is one of {string.Join(", ", Kinds)}");
    }
}
