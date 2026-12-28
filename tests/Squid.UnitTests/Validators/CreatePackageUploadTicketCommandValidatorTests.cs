using Squid.Core.Validators.Apps;
using Squid.Core.Validators.BuiltInPackages;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.BuiltInPackages;

namespace Squid.UnitTests.Validators;

/// <summary>A curl ticket names its file exactly (pinned, unchanged); a page ticket may leave out both size and SHA-256, never only one.</summary>
public class CreatePackageUploadTicketCommandValidatorTests
{
    private static readonly string Sha = new('a', 64);

    [Theory]
    [InlineData(PackageUploadMode.Curl, 42L, "sha", true)]
    [InlineData(PackageUploadMode.Curl, null, null, false)]
    [InlineData(PackageUploadMode.Curl, 42L, null, false)]
    [InlineData(PackageUploadMode.Curl, null, "sha", false)]
    [InlineData(PackageUploadMode.Curl, 0L, "sha", false)]
    [InlineData(PackageUploadMode.Curl, 42L, "not-hex", false)]
    [InlineData(PackageUploadMode.Page, null, null, true)]
    [InlineData(PackageUploadMode.Page, 42L, "sha", true)]
    [InlineData(PackageUploadMode.Page, 42L, null, false)]
    [InlineData(PackageUploadMode.Page, null, "sha", false)]
    [InlineData(PackageUploadMode.Page, 0L, "sha", false)]
    [InlineData((PackageUploadMode)7, 42L, "sha", false)]
    public void TheFile_IsNamedExactly_OrInPageModeNotAtAll(PackageUploadMode mode, long? sizeBytes, string sha256, bool valid)
    {
        var command = new CreatePackageUploadTicketCommand { SpaceId = 1, PackageId = "Acme.Web", Mode = mode, SizeBytes = sizeBytes, Sha256 = sha256 == "sha" ? Sha : sha256 };

        new CreatePackageUploadTicketCommandValidator().Validate(command).IsValid.ShouldBe(valid);
        new CreateAppUploadTicketCommandValidator().Validate(new CreateAppUploadTicketCommand { SpaceId = 1, ProjectId = 2, Mode = mode, SizeBytes = sizeBytes, Sha256 = command.Sha256 }).IsValid.ShouldBe(valid, "an app's ticket names its file the same way");
    }

    [Theory]
    [InlineData("page", PackageUploadMode.Page)]
    [InlineData("Page", PackageUploadMode.Page)]
    [InlineData("curl", PackageUploadMode.Curl)]
    [InlineData("1", PackageUploadMode.Page)]
    public void TheMode_IsReadAsANameInAnyCase_OrItsNumber(string json, PackageUploadMode mode)
    {
        var value = json == "1" ? "1" : $"\"{json}\"";

        System.Text.Json.JsonSerializer.Deserialize<CreatePackageUploadTicketCommand>($"{{\"mode\":{value}}}", new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.Mode.ShouldBe(mode);
    }

    // The names are a contract (the web app and skills send them; the ticket stores the number): never renumbered or renamed.
    [Fact]
    public void TheModesAndStates_ArePinned()
    {
        ((int)PackageUploadMode.Curl, (int)PackageUploadMode.Page).ShouldBe((0, 1));
        ((short)PackageUploadTicketState.Pending, (short)PackageUploadTicketState.Uploaded, (short)PackageUploadTicketState.Failed).ShouldBe(((short)1, (short)2, (short)3));
        Squid.Message.Constants.PackageUploadHeaders.SizeBytes.ShouldBe("X-Squid-File-Size");
        Squid.Message.Constants.PackageUploadHeaders.Sha256.ShouldBe("X-Squid-File-Sha256");
    }
}
