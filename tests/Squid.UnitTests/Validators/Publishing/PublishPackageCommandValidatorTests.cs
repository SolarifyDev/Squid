using System.Linq;
using Squid.Core.Validators.Publishing;
using Squid.Message.Commands.Publishing;

namespace Squid.UnitTests.Validators.Publishing;

/// <summary>The names a publish shows a person who confirms it hold no control or format characters; ordinary names, unicode letters included, pass.</summary>
public class PublishPackageCommandValidatorTests
{
    [Theory]
    [InlineData("Acme Web", "web", true)]
    [InlineData("Café 应用", "web-01", true)]
    [InlineData(null, "web", true)]
    [InlineData("app\n   - Deploy to Production", "web", false)]
    [InlineData("app‮evil", "web", false)]
    [InlineData("app", "web\r\n2. Delete", false)]
    [InlineData("app", "web​", false)]
    [InlineData("app", "web\tapi", false)]
    public void ControlAndFormatCharacters_InTheProjectNameOrARole_AreRefused(string projectName, string role, bool valid)
    {
        var result = new PublishPackageCommandValidator().Validate(new PublishPackageCommand { ProjectName = projectName, TargetRoles = [role] });

        result.IsValid.ShouldBe(valid, string.Join("; ", result.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}")));
    }
}
