using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

public class PackageUploadPagesContractTests
{
    // The web app serves this route, every page link an agent hands a person points at it, and the log masks the ticket after it: changing it breaks all three.
    [Fact]
    public void TheUploadPage_IsUploadsSlashTheTicket()
    {
        PackageUploadPages.Prefix.ShouldBe("/uploads/");
        PackageUploadPages.PagePath("squ1.abc-_.def").ShouldBe("/uploads/squ1.abc-_.def");
        PackageUploadPages.PagePath("a/b").ShouldBe("/uploads/a%2Fb");
    }
}
