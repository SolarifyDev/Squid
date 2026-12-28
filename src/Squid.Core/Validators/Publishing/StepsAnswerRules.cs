using System.Linq.Expressions;
using FluentValidation;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Validators.Publishing;

/// <summary>What every command that says what happens to steps changed by hand has to hold.</summary>
internal static class StepsAnswerRules
{
    public static void Add<T>(AbstractValidator<T> validator, Expression<Func<T, string>> steps, Expression<Func<T, string>> sha256)
    {
        var answer = steps.Compile();
        var shown = sha256.Compile();

        validator.RuleFor(steps).Must(s => s is null or PublishStepsAnswers.Keep or PublishStepsAnswers.Replace).WithMessage($"The steps can be kept ({PublishStepsAnswers.Keep}) or made again ({PublishStepsAnswers.Replace}).");

        // Without saying which, the answer would count for whatever somebody makes of the steps meanwhile.
        validator.RuleFor(sha256).NotEmpty().When(c => answer(c) == PublishStepsAnswers.Replace).WithMessage("Say with stepsSha256 which steps may be lost; the refusal names it.");
        validator.RuleFor(sha256).Matches("^[0-9a-fA-F]{64}$").When(c => !string.IsNullOrEmpty(shown(c))).WithMessage("The SHA-256 has to be 64 hexadecimal digits.");
    }
}
