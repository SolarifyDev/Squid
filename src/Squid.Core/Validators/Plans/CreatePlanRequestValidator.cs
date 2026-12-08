using System.Text.RegularExpressions;
using FluentValidation;
using Squid.Message.Requests.Plans;

namespace Squid.Core.Validators.Plans;

/// <summary>The shape of a plan: one to <see cref="CreatePlanRequest.MaxOperations"/> operations, each naming an operation, with a unique <c>ref</c> of lower-case letters, digits, '-' and '_'.</summary>
public partial class CreatePlanRequestValidator : FluentMessageValidator<CreatePlanRequest>
{
    public const string RefPattern = "^[a-z][a-z0-9_-]{0,31}$";

    public CreatePlanRequestValidator()
    {
        RuleFor(r => r.Operations).NotEmpty().Must(o => o.Count <= CreatePlanRequest.MaxOperations).WithMessage($"A plan holds at most {CreatePlanRequest.MaxOperations} operations");
        RuleFor(r => r.Operations).Must(HaveUniqueRefs).WithMessage("Every ref of a plan is unique");
        RuleForEach(r => r.Operations).ChildRules(operation =>
        {
            operation.RuleFor(o => o.OperationId).NotEmpty();
            operation.RuleFor(o => o.Ref).NotEmpty().Matches(Ref()).WithMessage($"A ref matches {RefPattern}");
        });
    }

    private static bool HaveUniqueRefs(List<Message.Models.Plans.PlanOperationDto> operations) => operations == null || operations.Select(o => o?.Ref).Where(r => r != null).GroupBy(r => r, StringComparer.Ordinal).All(g => g.Count() == 1);

    [GeneratedRegex(RefPattern)]
    private static partial Regex Ref();
}
