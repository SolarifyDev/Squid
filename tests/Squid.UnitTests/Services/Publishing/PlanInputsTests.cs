using System.Linq;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

public class PlanInputsTests
{
    private static DeploymentPlan PlanWith(PlanInputType type, string name = "hostPort") => new() { Inputs = [new PlanInput { Name = name, Description = "the port", Type = type }] };

    [Theory]
    [InlineData("8080", "8080")]
    [InlineData(" 80 ", "80")]
    [InlineData("65535", "65535")]
    [InlineData("1", "1")]
    public void ATcpPort_IsAcceptedAndNormalised(string given, string expected)
    {
        PlanInputs.Validate(PlanWith(PlanInputType.TcpPort), new Dictionary<string, string> { ["hostPort"] = given })["hostPort"].ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-1")]
    [InlineData("80; touch x")]
    [InlineData("08x")]
    public void ABadTcpPort_NamesTheInput(string given)
    {
        var ex = Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.TcpPort), new Dictionary<string, string> { ["hostPort"] = given }));

        ex.Input.ShouldBe("hostPort");
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData(" ", "auto")]
    [InlineData("auto", "auto")]
    [InlineData("8080", "8080")]
    public void AnAutomaticPort_IsUsedWhenNoneIsGiven_OnlyWhereItIsAllowed(string given, string expected)
    {
        var inputs = new Dictionary<string, string> { ["hostPort"] = given };

        PlanInputs.ValidateWithAutomaticPort(PlanWith(PlanInputType.TcpPort), inputs)["hostPort"].ShouldBe(expected);

        if (expected == PlanInputs.AutomaticPort) Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.TcpPort), inputs));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("AUTO")]
    public void AnAutomaticPort_DoesNotLetABadPortThrough(string given)
    {
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.ValidateWithAutomaticPort(PlanWith(PlanInputType.TcpPort), new Dictionary<string, string> { ["hostPort"] = given }));
    }

    [Theory]
    [InlineData("/app/data", "/app/data")]
    [InlineData(" /app/data/ ", "/app/data")]
    [InlineData("/data", "/data")]
    [InlineData("/usr/src/app/uploads", "/usr/src/app/uploads")]
    [InlineData("/var/lib/shop", "/var/lib/shop")]
    [InlineData("/root/.n8n", "/root/.n8n")]
    [InlineData("/etcetera", "/etcetera")]
    public void AFolderToKeep_IsTrimmed(string given, string expected)
    {
        PlanInputs.Validate(PlanWith(PlanInputType.ContainerFolder, "keepFolder"), new Dictionary<string, string> { ["keepFolder"] = given })["keepFolder"].ShouldBe(expected);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("data")]
    [InlineData("./data")]
    [InlineData("/app/../etc")]
    [InlineData("/app/..")]
    [InlineData("/app/./data")]
    [InlineData("/app//data")]
    [InlineData("/app:/etc")]
    [InlineData("/app,src=/etc")]
    [InlineData("/app\n/data")]
    [InlineData("/app data")]
    [InlineData("/app'data")]
    [InlineData("/$(id)")]
    [InlineData("/#{Squid.Environment.Name}")]
    [InlineData("C:\\data")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("/data/docker.sock")]
    [InlineData("/data/Docker.Sock/x")]
    [InlineData("/proc")]
    [InlineData("/proc/1")]
    [InlineData("/sys/fs")]
    [InlineData("/dev/shm")]
    [InlineData("/etc")]
    [InlineData("/etc/nginx")]
    [InlineData("/run/secrets")]
    [InlineData("/usr")]
    [InlineData("/usr/bin")]
    [InlineData("/lib/x")]
    [InlineData("/var")]
    [InlineData("/var/lib")]
    public void AFolderThatCannotBeKept_IsRefused(string given)
    {
        var plan = PlanWith(PlanInputType.ContainerFolder, "keepFolder");

        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(plan, new Dictionary<string, string> { ["keepFolder"] = given })).Input.ShouldBe("keepFolder");
    }

    [Fact]
    public void AFolderNameThatIsTooLong_IsRefused()
    {
        KeepFolderRules.ProblemOf("/" + new string('a', KeepFolderRules.MaxLength - 1)).ShouldBeNull();
        KeepFolderRules.ProblemOf("/" + new string('a', KeepFolderRules.MaxLength)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("/healthz", "/healthz")]
    [InlineData(" healthz?full=1 ", "/healthz?full=1")]
    [InlineData("/", "/")]
    public void AnHttpPath_IsTrimmed_AndStartsWithASlash(string given, string expected)
    {
        PlanInputs.Validate(PlanWith(PlanInputType.HttpPath, "healthPath"), new Dictionary<string, string> { ["healthPath"] = given })["healthPath"].ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/a b")]
    [InlineData("/a\nb")]
    [InlineData("/a'b")]
    [InlineData("/#{Squid.Environment.Name}")]
    [InlineData("/a\\b")]
    public void ABadHttpPath_IsRefused(string given)
    {
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.HttpPath, "healthPath"), new Dictionary<string, string> { ["healthPath"] = given }));
    }

    [Theory]
    [InlineData("nginx", "nginx")]
    [InlineData(" registry.example.com/shop:1.2.0 ", "registry.example.com/shop:1.2.0")]
    [InlineData("localhost:5000/team/app_web:v2-rc.1", "localhost:5000/team/app_web:v2-rc.1")]
    [InlineData("ghcr.io/acme/web@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "ghcr.io/acme/web@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("Registry.Example.com:443/a/b:Tag_1@sha256:0123456789abcdef0123456789abcdef", "Registry.Example.com:443/a/b:Tag_1@sha256:0123456789abcdef0123456789abcdef")]
    public void AContainerImage_IsAcceptedAndTrimmed(string given, string expected)
    {
        PlanInputs.Validate(PlanWith(PlanInputType.ContainerImage, "image"), new Dictionary<string, string> { ["image"] = given })["image"].ShouldBe(expected);
    }

    // Nothing that could break out of the JSON or YAML the step renders the image into: no quote, backslash, space, variable or line break.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Shop")]
    [InlineData("shop:1.0\"},{\"Name\":\"x")]
    [InlineData("shop:1.0\\")]
    [InlineData("shop 1.0")]
    [InlineData("#{Squid.Publish.Input.image}")]
    [InlineData("shop:1.0\nimage: evil")]
    [InlineData("shop:")]
    [InlineData("shop@sha256:short")]
    [InlineData("-shop")]
    public void ABadContainerImage_NamesTheInput(string given)
    {
        var ex = Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.ContainerImage, "image"), new Dictionary<string, string> { ["image"] = given }));

        ex.Input.ShouldBe("image");
        ex.Message.ShouldContain("registry.example.com/shop:1.2.0");
    }

    [Fact]
    public void AContainerImage_LongerThanTheCap_IsRefused()
    {
        var image = "shop:" + new string('a', 120);
        var tooLong = string.Join('/', Enumerable.Repeat("a", PlanInputs.MaxImageReferenceLength / 2)) + "/shop";

        PlanInputs.Validate(PlanWith(PlanInputType.ContainerImage, "image"), new Dictionary<string, string> { ["image"] = image })["image"].ShouldBe(image);
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.ContainerImage, "image"), new Dictionary<string, string> { ["image"] = tooLong }));
    }

    [Theory]
    [InlineData("apps", "apps")]
    [InlineData(" team-a ", "team-a")]
    [InlineData("a", "a")]
    public void AKubernetesNamespace_IsAcceptedAndTrimmed(string given, string expected)
    {
        PlanInputs.Validate(PlanWith(PlanInputType.KubernetesNamespace, "namespace"), new Dictionary<string, string> { ["namespace"] = given })["namespace"].ShouldBe(expected);
    }

    [Theory]
    [InlineData("Apps")]
    [InlineData("-apps")]
    [InlineData("apps-")]
    [InlineData("a.b")]
    [InlineData("#{Squid.Environment.Name}")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void ABadKubernetesNamespace_NamesTheInput(string given)
    {
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.KubernetesNamespace, "namespace"), new Dictionary<string, string> { ["namespace"] = given })).Input.ShouldBe("namespace");
    }

    // Left empty, an optional input is kept empty (clearing a value given before); given, it is checked like any other.
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("  ", "")]
    [InlineData("apps", "apps")]
    public void AnOptionalInput_MayBeLeftEmpty(string given, string expected)
    {
        var plan = new DeploymentPlan { Inputs = [new PlanInput { Name = "namespace", Description = "the namespace", Type = PlanInputType.KubernetesNamespace, Optional = true }] };
        var values = given == null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["namespace"] = given };

        PlanInputs.Validate(plan, values)["namespace"].ShouldBe(expected);
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(plan, new Dictionary<string, string> { ["namespace"] = "Not Valid" }));
    }

    [Fact]
    public void NoInputsGiven_ForADeclaredOne_IsRefused()
    {
        Should.Throw<RecipeInputInvalidException>(() => PlanInputs.Validate(PlanWith(PlanInputType.TcpPort), null));
    }

    [Fact]
    public void TheNameIsMatchedIgnoringCase()
    {
        PlanInputs.Validate(PlanWith(PlanInputType.TcpPort), new Dictionary<string, string> { ["HOSTPORT"] = "81" })["hostPort"].ShouldBe("81");
    }

    [Fact]
    public void ARecipeThatDeclaresNoInputs_NeedsNone_AndAnyoneCanAddOneWithoutTouchingThisClass()
    {
        PlanInputs.Validate(new DeploymentPlan(), null).ShouldBeEmpty();
        PlanInputs.Validate(PlanWith(PlanInputType.TcpPort, "adminPort"), new Dictionary<string, string> { ["adminPort"] = "9000" })["adminPort"].ShouldBe("9000");
    }

    [Fact]
    public void AnUnknownType_IsAProgrammingError_NotAUserError()
    {
        Should.Throw<InvalidOperationException>(() => PlanInputs.Validate(PlanWith((PlanInputType)99), new Dictionary<string, string> { ["hostPort"] = "1" }));
    }
}
