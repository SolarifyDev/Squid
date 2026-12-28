using Squid.Calamari.Tests.TestSupport;
using Squid.Calamari.Host;

namespace Squid.Calamari.Tests.Calamari.Package;

public class DeployPackageCliCommandHandlerTests
{
    [Fact]
    public void Descriptor_IsDeployPackage()
    {
        var handler = new DeployPackageCliCommandHandler();
        handler.Descriptor.Name.ShouldBe("deploy-package");
        handler.Descriptor.Usage.ShouldContain("--archive=");
    }

    [Fact]
    public void CoreCommandModule_RegistersDeployPackage()
    {
        var names = new CoreCommandModule().CreateHandlers().Select(h => h.Descriptor.Name).ToList();
        names.ShouldContain("deploy-package");
    }

    // The server asks this before it sends a package whose scripts are to be left out, and takes the name in the answer for a yes: it has to be in the help of the program itself.
    [Fact]
    public async Task TheHelp_NamesTheVariableTheServerLooksFor()
    {
        var help = await CalamariTestHost.InvokeCliAsync(null, "deploy-package", "--help");

        help.ExitCode.ShouldBe(0);
        help.Stdout.ShouldContain("Squid.Action.Package.RunPackageScripts");
    }
}
