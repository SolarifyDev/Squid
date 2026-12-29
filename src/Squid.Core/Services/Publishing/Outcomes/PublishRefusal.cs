using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>Why the publish of an app was refused, for finding what helps.</summary>
/// <param name="Reason">One of <see cref="PlanIssueCodes"/> or <see cref="PublishRefusalReasons"/>.</param>
/// <param name="Field">The field of <see cref="StartAppSetupCommand"/> that was refused, by its name in the request; null when it was none of them.</param>
public sealed record PublishRefusal(string Reason, string Field = null)
{
    private const string InputsPrefix = "inputs.";

    private static readonly HashSet<string> Fields = typeof(StartAppSetupCommand).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToHashSet(StringComparer.Ordinal);

    // The codes of a plan never change once published, and for the first ones they say only that it was refused.
    public static PublishRefusal Of(Exception exception) => exception switch
    {
        PublishProjectNameConflictException => new(PublishRefusalReasons.NameTaken, "name"),
        PublishDefaultsMissingException => new(PublishRefusalReasons.SpaceNotReady),
        AppServerNotUsableException => new(PublishRefusalReasons.ServerNotUsable),
        AppServerChangeException => new(PublishRefusalReasons.ServerFixed),
        AppAlreadyExistsException => new(PublishRefusalReasons.AppExists),
        AppUploadRefusedException => new(PublishRefusalReasons.PackageShared),
        ValidationException validation => new(PlanIssueCodes.ValidationFailed, FieldOf(validation)),
        _ => OfPlan(PublishPackagePreviewer.BlockerOf(exception))
    };

    public static bool IsField(string name) => name != null && Fields.Contains(name);

    // Something inside a list is about the list: which one it was may name a variable.
    private static string FieldOf(ValidationException exception)
    {
        var name = JsonNamingPolicy.CamelCase.ConvertName((exception.Errors.FirstOrDefault()?.PropertyName ?? string.Empty).Split('.', '[')[0]);

        return IsField(name) ? name : null;
    }

    private static PublishRefusal OfPlan(Squid.Message.Models.Plans.PlanIssueDto issue)
    {
        var name = issue.Field?.StartsWith(InputsPrefix, StringComparison.Ordinal) == true ? issue.Field[InputsPrefix.Length..] : issue.Field;

        return new PublishRefusal(issue.Code, IsField(name) ? name : null);
    }
}
