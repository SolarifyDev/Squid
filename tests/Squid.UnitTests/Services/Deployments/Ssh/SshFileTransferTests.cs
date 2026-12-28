using System.IO;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Ssh;

namespace Squid.UnitTests.Services.Deployments.Ssh;

public class SshFileTransferTests
{
    // === a private file ===

    [Fact]
    public void APrivateFile_IsRestrictedWhileItIsStillEmpty()
    {
        var steps = new List<string>();
        var server = Server(steps);

        SshFileTransfer.UploadPrivateBytes(server.Object, "secret"u8.ToArray(), "/work/values.txt");

        steps.ShouldBe(["upload 0", "chmod 600", "upload 6"]);
    }

    [Theory]
    [InlineData(typeof(SftpPermissionDeniedException))]
    [InlineData(typeof(SshException))]
    [InlineData(typeof(NotSupportedException))]
    public void APrivateFile_ThatCannotBeRestricted_IsNotSent_AndSaysWhatToDo(Type refusal)
    {
        var steps = new List<string>();
        var server = Server(steps);
        server.Setup(s => s.ChangePermissions(It.IsAny<string>(), It.IsAny<short>())).Throws((Exception)Activator.CreateInstance(refusal, "refused"));

        var failure = Should.Throw<DeploymentScriptException>(() => SshFileTransfer.UploadPrivateBytes(server.Object, "secret"u8.ToArray(), "/work/values.txt"));

        steps.ShouldBe(["upload 0"], "nothing of the content may reach a file others can read");
        failure.Message.ShouldContain("/work/values.txt");
        failure.Message.ShouldContain("Allow the account to change permissions");
    }

    private static Mock<ISftpClient> Server(List<string> steps)
    {
        var server = new Mock<ISftpClient>();
        server.Setup(s => s.GetAttributes(It.IsAny<string>())).Throws(new SftpPathNotFoundException("none"));
        server.Setup(s => s.UploadFile(It.IsAny<Stream>(), It.IsAny<string>(), true, It.IsAny<Action<ulong>>())).Callback<Stream, string, bool, Action<ulong>>((content, _, _, _) => steps.Add($"upload {content.Length}"));
        server.Setup(s => s.ChangePermissions(It.IsAny<string>(), It.IsAny<short>())).Callback<string, short>((_, mode) => steps.Add($"chmod {mode}"));

        return server;
    }

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Theory]
    [InlineData(new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F })]
    [InlineData(new byte[] { })]
    public void ComputeLocalSha256_ReturnsCorrectHash(byte[] data)
    {
        SshFileTransfer.ComputeLocalSha256(data).ShouldBe(Sha256Hex(data));
    }

    [Fact]
    public void ComputeLocalSha256_SameDataProducesSameHash()
    {
        var data = Encoding.UTF8.GetBytes("test script content");

        var hash1 = SshFileTransfer.ComputeLocalSha256(data);
        var hash2 = SshFileTransfer.ComputeLocalSha256(data);

        hash1.ShouldBe(hash2);
    }

    [Fact]
    public void ComputeLocalSha256_DifferentDataProducesDifferentHash()
    {
        var data1 = Encoding.UTF8.GetBytes("content A");
        var data2 = Encoding.UTF8.GetBytes("content B");

        SshFileTransfer.ComputeLocalSha256(data1).ShouldNotBe(SshFileTransfer.ComputeLocalSha256(data2));
    }

    [Fact]
    public void ComputeLocalSha256_ReturnsLowercaseHex()
    {
        var data = "hello"u8.ToArray();
        var hash = SshFileTransfer.ComputeLocalSha256(data);

        hash.ShouldBe(Sha256Hex(data));
        hash.ShouldBe(hash.ToLowerInvariant());
        hash.Length.ShouldBe(64);
    }

    [Fact]
    public void GetDirectoryCreationPaths_AbsoluteUnixPath_PreservesLeadingSlash()
    {
        var result = SshFileTransfer.GetDirectoryCreationPaths("/Users/mars/.squid/Work/274");

        result.ShouldBe(new[]
        {
            "/Users",
            "/Users/mars",
            "/Users/mars/.squid",
            "/Users/mars/.squid/Work",
            "/Users/mars/.squid/Work/274"
        });
    }

    [Fact]
    public void GetDirectoryCreationPaths_RelativePath_RemainsRelative()
    {
        var result = SshFileTransfer.GetDirectoryCreationPaths(".squid/Work/274");

        result.ShouldBe(new[]
        {
            ".squid",
            ".squid/Work",
            ".squid/Work/274"
        });
    }

    [Fact]
    public void GetDirectoryCreationPaths_EmptyPath_ReturnsEmpty()
    {
        SshFileTransfer.GetDirectoryCreationPaths(string.Empty).ShouldBeEmpty();
    }
}
