using Squid.Api.Mcp;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// What an agent is told after preparing an upload and after each status of the upload: a curl ticket runs its curl (pinned, unchanged); a page
/// ticket sends the person to the page and waits on its ticketId; an uploaded file goes on to the recipes with the version that was stored.
/// </summary>
public class McpUploadNextStepsTests
{
    private static readonly DateTimeOffset ExpiresAt = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ACurlTicket_StillSaysRunTheCurl_OrOpenThePage()
    {
        var next = McpNextSteps.ForRead(new PackageUploadTicketDto { TicketId = "t1", Curl = "curl …", PageUrl = "https://squid.example.com/uploads/squ1.x", ExpiresAt = ExpiresAt });

        next.ShouldBe($"If you can run a shell, run the curl with <file> replaced by the file's path, before 2026-12-06 10:00:00 UTC; otherwise ask the user to open https://squid.example.com/uploads/squ1.x and choose the file. Then call {McpTools.RecommendRecipes} with the package id and version.");
    }

    [Fact]
    public void APageTicket_SendsThePersonToThePage_AndWaitsOnItsTicketId()
    {
        var next = McpNextSteps.ForRead(new PackageUploadTicketDto { TicketId = "t1", Mode = PackageUploadMode.Page, Curl = null, PageUrl = "https://squid.example.com/uploads/squ1.x", ExpiresAt = ExpiresAt });

        next.ShouldContain("open https://squid.example.com/uploads/squ1.x");
        next.ShouldContain($"{McpTools.WaitUpload} with ticketId t1");
        next.ShouldNotContain("curl");
    }

    [Theory]
    [InlineData(PackageUploadTicketState.Uploaded, false, false, "squid_recommend_recipes with packageId Acme.Web and version 1.4.0")]
    [InlineData(PackageUploadTicketState.Pending, true, false, "squid_prepare_package_upload again")]
    [InlineData(PackageUploadTicketState.Failed, true, false, "expired before a file was stored (The upload broke off.). Prepare a new one: Call squid_prepare_package_upload again")]
    [InlineData(PackageUploadTicketState.Pending, false, true, "being uploaded now: call squid_wait_upload again with ticketId t1")]
    [InlineData(PackageUploadTicketState.Failed, false, false, "The last upload failed or was refused (The upload broke off.); nothing was stored. Tell the user")]
    [InlineData(PackageUploadTicketState.Pending, false, false, "No file has arrived yet")]
    public void EachStatus_SaysWhatToDoNext(PackageUploadTicketState state, bool expired, bool uploading, string expected)
    {
        var status = new PackageUploadTicketStatusDto { TicketId = "t1", PackageId = "Acme.Web", Version = "1.4.0", State = state, IsExpired = expired, IsUploading = uploading, Error = state == PackageUploadTicketState.Failed ? "The upload broke off." : null, ExpiresAt = ExpiresAt };

        McpNextSteps.ForRead(status).ShouldContain(expected);
    }
}
