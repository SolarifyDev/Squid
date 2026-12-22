using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Git;

public class GitPolicyTests
{
    [Theory]
    [InlineData("https://github.com/a/b", true)]
    [InlineData(" https://git.example.com:8443/group/sub/app.git/ ", true)]
    [InlineData("http://github.com/a/b", false)]
    [InlineData("ssh://git@github.com/a/b", false)]
    [InlineData("git@github.com:a/b.git", false)]
    [InlineData("file:///etc", false)]
    [InlineData("https://user:secret@github.com/a/b", false)]
    [InlineData("https://github.com/a/b?token=x", false)]
    [InlineData("https://github.com/a/b#main", false)]
    [InlineData("https://github.com/a b", false)]
    [InlineData("--upload-pack=x", false)]
    [InlineData("https://a\u200d.example/b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyPlainHttpsAddressesAreAccepted(string url, bool expected) => GitNames.TryParseUrl(url, out _).ShouldBe(expected);

    [Fact]
    public void AnInternationalHost_IsHandedOverInAscii()
    {
        GitNames.TryParseUrl("https://bücher.de:8443/a/b", out var url).ShouldBeTrue();

        url.AbsoluteUri.ShouldBe("https://xn--bcher-kva.de:8443/a/b");
        url.IdnHost.ShouldBe("xn--bcher-kva.de");
    }

    [Theory]
    [InlineData("main", true)]
    [InlineData("release/1.2", true)]
    [InlineData("-x", false)]
    [InlineData("refs/heads/main", false)]
    [InlineData("a..b", false)]
    [InlineData("a:b", false)]
    [InlineData("a^{}", false)]
    [InlineData("a*", false)]
    [InlineData("a b", false)]
    [InlineData("a//b", false)]
    [InlineData("/a", false)]
    [InlineData("a/", false)]
    [InlineData("a.lock", false)]
    [InlineData("a.", false)]
    [InlineData("@", false)]
    [InlineData("a@{1}", false)]
    public void OnlyShortReferenceNamesAreAccepted(string name, bool expected) => GitNames.IsShortReference(name).ShouldBe(expected);

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("fe80::1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("::127.0.0.1")]
    [InlineData("fd00:ec2::23")]
    [InlineData("0.0.0.0")]
    public async Task AHostWithOneRefusedAddress_IsRefused(string address)
        => (await Should.ThrowAsync<GitSourceException>(() => PrepareAsync("https://git.example.com/a", new GitSourceSetting(), "140.82.112.3", address))).Kind.ShouldBe(GitSourceErrorKind.AddressDenied);

    [Fact]
    public async Task AnAddressWrittenAsANumber_IsCheckedToo()
        => (await Should.ThrowAsync<GitSourceException>(() => PrepareAsync("https://169.254.169.254/a", new GitSourceSetting()))).Kind.ShouldBe(GitSourceErrorKind.AddressDenied);

    [Fact]
    public async Task AnOrdinaryHost_IsReachedDirectlyAtTheCheckedAddresses()
    {
        var options = await PrepareAsync("https://git.example.com:8443/a", new GitSourceSetting(), "10.0.0.5", "2001:db8::1");

        options.Resolve.ShouldBe("git.example.com:8443:10.0.0.5,[2001:db8::1]");
        options.UseProxy.ShouldBeFalse();
    }

    [Theory]
    [InlineData("git.example.com")]
    [InlineData("*.example.com")]
    public async Task ATrustedHost_MayBeAnywhereAndUsesTheProxy(string trusted)
    {
        var options = await PrepareAsync("https://git.example.com/a", new GitSourceSetting { TrustedHosts = [trusted] }, "127.0.0.1");

        options.Resolve.ShouldBeNull();
        options.UseProxy.ShouldBeTrue();
    }

    [Fact]
    public async Task ANameThatDoesNotResolve_SaysSo()
        => (await Should.ThrowAsync<GitSourceException>(() => GitConnectionPolicy.PrepareAsync(new Uri("https://git.example.com/a"), new GitSourceSetting(), (_, _) => throw new SocketException(), CancellationToken.None))).Kind.ShouldBe(GitSourceErrorKind.HostNotFound);

    [Theory]
    [InlineData("fatal: could not read Username for 'https://github.com': terminal prompts disabled", false, GitSourceErrorKind.RepositoryNotFoundOrPrivate)]
    [InlineData("fatal: could not read Username for 'https://github.com': terminal prompts disabled", true, GitSourceErrorKind.CredentialRejected)]
    [InlineData("fatal: Authentication failed for 'https://github.com/a/b/'", true, GitSourceErrorKind.CredentialRejected)]
    [InlineData("fatal: unable to access 'https://x/': The requested URL returned error: 403", false, GitSourceErrorKind.RepositoryNotFoundOrPrivate)]
    [InlineData("fatal: unable to access 'https://x/': The requested URL returned error: 301", false, GitSourceErrorKind.Redirected)]
    [InlineData("fatal: unable to access 'https://x/': SSL certificate problem: self signed certificate", false, GitSourceErrorKind.CertificateNotTrusted)]
    [InlineData("fatal: unable to access 'https://x/': Failed to connect to x port 443: Connection refused", false, GitSourceErrorKind.Unreachable)]
    [InlineData("fatal: unable to access 'https://x/': SSL_connect: SSL_ERROR_SYSCALL in connection to x:443", false, GitSourceErrorKind.Unreachable)]
    [InlineData("fatal: unable to access 'https://x/acme/certificate-api.git/': Failed to connect to x port 443", false, GitSourceErrorKind.Unreachable)]
    [InlineData("fatal: attempting to allocate 1600000001 over limit 1073741824", false, GitSourceErrorKind.TooLarge)]
    [InlineData("remote: fatal: Authentication failed\nfatal: something new", true, GitSourceErrorKind.Failed)]
    public void AFailure_IsReadFromGitsOwnLinesOnly(string error, bool hasCredential, GitSourceErrorKind expected) => GitFailure.KindOf(error, hasCredential).ShouldBe(expected);

    [Fact]
    public void EveryKind_HasItsOwnMessage()
        => Enum.GetValues<GitSourceErrorKind>().Select(k => new GitSourceException(k).Message).Distinct().Count().ShouldBe(Enum.GetValues<GitSourceErrorKind>().Length);

    [Fact]
    public void ACredential_NeverPrintsItself() => new GitSource("https://x/a", "main", new GitCredential("user", "secret")).ToString().ShouldNotContain("secret");

    [Fact]
    public void Settings_ComeFromTheirSection_AndIgnoreValuesThatMakeNoSense()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["GitSource:TrustedHosts:0"] = "git.internal",
            ["GitSource:MaxFiles"] = "7",
            ["GitSource:MaxSizeMegabytes"] = "0"
        }).Build();

        var setting = new GitSourceSetting(configuration);

        setting.Trusts("GIT.internal").ShouldBeTrue();
        setting.Trusts("other").ShouldBeFalse();
        setting.MaxFiles.ShouldBe(7);
        setting.MaxSizeMegabytes.ShouldBe(GitSourceSetting.DefaultMaxSizeMegabytes);
    }

    private static Task<GitProcessOptions> PrepareAsync(string url, GitSourceSetting setting, params string[] addresses)
        => GitConnectionPolicy.PrepareAsync(new Uri(url), setting, (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()), CancellationToken.None);
}
