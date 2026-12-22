using System.Linq;
using System.Reflection;
using Squid.Core.Services.Plans.Previewers.Deployments;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Models.Deployments.Deployment;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>
/// The guard against a hidden input: every public settable property of <see cref="CreateDeploymentCommand"/> is either shown by a line of the details a
/// person confirms, or on a short list of exemptions with the reason it is not. A property added later is neither, so this fails until someone shows it or
/// says why it is not shown. Each property is set to a non-default value alone, on top of a request at its defaults, and the lines must change.
/// </summary>
public class CreateDeploymentCommandDetailsCoverageTests
{
    private static readonly Dictionary<string, string> Exempt = new()
    {
        [nameof(CreateDeploymentCommand.SpaceId)] = "routing: the space is what the plan and its approval are made in, and the release must be in it; it is not an input of the deployment",
        [nameof(CreateDeploymentCommand.ReleaseVersion)] = "a check, not a choice: the first line already names the release's version as the server holds it, and a release of another version is refused as a blocker, so a plan that shows the deployment only ever holds the version named",
        [nameof(CreateDeploymentCommand.ReleaseId)] = "named by what the server holds for it (its version and project in the first line), never by the id a caller sent"
    };

    public static IEnumerable<object[]> Properties() => Settable().Select(p => new object[] { p.Name });

    private static IEnumerable<PropertyInfo> Settable() => typeof(CreateDeploymentCommand).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.SetMethod is { IsPublic: true });

    [Theory]
    [MemberData(nameof(Properties))]
    public void EveryProperty_IsShownByALine_OrIsExemptWithAReason(string name)
    {
        var property = typeof(CreateDeploymentCommand).GetProperty(name)!;
        var baseline = Lines(new CreateDeploymentCommand { ReleaseId = 2, EnvironmentId = 1 });
        var changed = new CreateDeploymentCommand { ReleaseId = 2, EnvironmentId = 1 };

        property.SetValue(changed, NonDefaultValue(property));

        if (Exempt.TryGetValue(name, out var reason))
        {
            reason.ShouldNotBeNullOrWhiteSpace();
            Lines(changed).ShouldBe(baseline, $"{name} is exempt ({reason}); if a line shows it now, take it off the exemption list");
            return;
        }

        Lines(changed).ShouldNotBe(baseline, $"{name} changes what the deployment does but no line of CreateDeploymentPreviewer.DetailsOf shows it: add a line, or (if a person need not see it) put it in the exemption list with the reason");
    }

    [Fact]
    public void EveryExemption_NamesAPropertyThatExists()
    {
        Exempt.Keys.ShouldAllBe(name => Settable().Any(p => p.Name == name));
    }

    private static List<string> Lines(CreateDeploymentCommand command) => CreateDeploymentPreviewer.DetailsOf(command, new DeploymentPreviewResult { ReleaseVersion = "1.1.0", ProjectId = 1, ProjectName = "Web Shop", EnvironmentName = "Development", Steps = [new() { StepName = "Deploy", IsApplicable = true, IsRunOnServer = true }] }).ToList();

    // A value that is not the default of its type; a type it cannot make one for fails the test, so a new kind of input is a decision, not a silent gap.
    private static object NonDefaultValue(PropertyInfo property) => property.PropertyType switch
    {
        var t when t == typeof(string) => "value-of-" + property.Name,
        var t when t == typeof(bool) => true,
        var t when t == typeof(int) => 7,
        var t when t == typeof(int?) => 7,
        var t when t == typeof(DateTimeOffset?) => new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
        var t when t == typeof(Dictionary<string, string>) => new Dictionary<string, string> { ["Name"] = "value" },
        var t when t == typeof(List<string>) => new List<string> { "5" },
        var t when t == typeof(List<int>) => new List<int> { 5 },
        var t => throw new InvalidOperationException($"{property.Name} is a {t.Name}: teach NonDefaultValue to make a non-default one, so the coverage check can see whether a line shows it")
    };
}
