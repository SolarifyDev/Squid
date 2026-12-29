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

    [Theory]
    [InlineData("https://github.com./a/b", "https://github.com/a/b")]
    [InlineData("https://git.example.com.:8443/a/b", "https://git.example.com:8443/a/b")]
    [InlineData("https://127.0.0.1./a/b", "https://127.0.0.1/a/b")]
    public void AHostWithAClosingDot_IsHandedOverWithoutIt(string text, string expected)
    {
        GitNames.TryParseUrl(text, out var url).ShouldBeTrue();

        url.AbsoluteUri.ShouldBe(expected);
    }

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
        => (await Should.ThrowAsync<GitSourceException>(() => GitConnectionPolicy.PrepareAsync(new Uri("https://git.example.com/a"), false, new GitSourceSetting(), (_, _) => throw new SocketException(), CancellationToken.None))).Kind.ShouldBe(GitSourceErrorKind.HostNotFound);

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

    [Theory]
    [InlineData("https://github.com/acme/shop", "https://github.com/acme/shop", null)]
    [InlineData(" https://github.com/acme/shop.git/ ", "https://github.com/acme/shop.git", null)]
    [InlineData("https://GitHub.com/acme/shop?tab=readme-ov-file#install", "https://github.com/acme/shop", null)]
    [InlineData("https://github.com/acme/shop/tree/main", "https://github.com/acme/shop", "main")]
    [InlineData("https://github.com./acme/shop/tree/main", "https://github.com/acme/shop", "main")]
    [InlineData("https://github.com/acme/shop/tree/feature/one/apps/web/", "https://github.com/acme/shop", "feature/one/apps/web")]
    [InlineData("https://github.com/acme/shop/tree/main/packages/@acme/my%20app", "https://github.com/acme/shop", "main/packages/@acme/my app")]
    [InlineData("https://gitee.com/acme/shop/tree/feature%2Fone/web", "https://gitee.com/acme/shop", "feature/one/web")]
    [InlineData("https://bitbucket.org/acme/shop/src/main/web", "https://bitbucket.org/acme/shop", "main/web")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/web/?at=feature%2Fone", "https://bitbucket.org/acme/shop", "feature/one/web")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/?at=main", "https://bitbucket.org/acme/shop", "main")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/web", "https://bitbucket.org/acme/shop", "0123456789abcdef0123456789abcdef01234567/web")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/web?at=", "https://bitbucket.org/acme/shop", "0123456789abcdef0123456789abcdef01234567/web")]
    [InlineData("https://bitbucket.org/acme/shop/src/main/web?at=other", "https://bitbucket.org/acme/shop", "main/web")]
    [InlineData("https://github.com/acme/shop/tree/0123456789abcdef0123456789abcdef01234567?at=main", "https://github.com/acme/shop", "0123456789abcdef0123456789abcdef01234567")]
    [InlineData("https://gitlab.com/group/sub/shop/-/tree/main/web?ref_type=heads", "https://gitlab.com/group/sub/shop", "main/web")]
    [InlineData("https://git.example.com:8443/group/shop/-/tree/v1", "https://git.example.com:8443/group/shop", "v1")]
    [InlineData("https://git.example.com/a/b/tree/c", "https://git.example.com/a/b/tree/c", null)]
    [InlineData("https://amy@bitbucket.org/acme/shop.git", "https://bitbucket.org/acme/shop.git", null)]
    [InlineData("https://amy:secret@git.example.com/shop.git", "https://git.example.com/shop.git", null)]
    [InlineData("https://bücher.de/a/b", "https://xn--bcher-kva.de/a/b", null)]
    public void AnAddress_IsReadAsPeopleCopyIt(string text, string url, string path)
    {
        GitAddress.TryRead(text, out var address).ShouldBeTrue();

        address.ShouldBe(new GitAddress(url, path));
    }

    // The kept address is read again for the next version, so it has to name the branch too.
    [Fact]
    public void TheKeptAddress_NamesTheBranch_AndMeansTheSame()
    {
        var kept = GitAddress.Clean("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/my%20app?at=feature%2Fone%23two");

        kept.ShouldBe("https://bitbucket.org/acme/shop/src/feature/one%23two/my%20app");
        GitAddress.TryRead(kept, out var address).ShouldBeTrue();
        address.Path.ShouldBe("feature/one#two/my app");
        GitAddress.Clean(kept).ShouldBe(kept);
    }

    [Theory]
    [InlineData("https://github.com/acme")]
    [InlineData("https://github.com/acme/shop/tree")]
    [InlineData("https://github.com/acme/shop/blob/main/Dockerfile")]
    [InlineData("https://github.com/acme/shop/pull/7")]
    [InlineData("https://gitlab.com/acme/shop/-/issues/7")]
    [InlineData("https://gitlab.com/acme/shop/-")]
    [InlineData("https://github.com/acme/shop/tree/main/..%2F..%2Fetc")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/web?at=..%2F..%2Fother%2Frepo")]
    [InlineData("https://bitbucket.org/acme/shop/src/0123456789abcdef0123456789abcdef01234567/web?at=a%252e%00b")]
    [InlineData("https://github.com/acme/shop/tree/main/a%00b")]
    [InlineData("https://github.com/acme/shop/tree/main%2F%2Fa")]
    [InlineData("https://github.com\\@evil.example/a/b")]
    [InlineData("https://git.example.com")]
    [InlineData("http://github.com/acme/shop")]
    [InlineData("git@github.com:acme/shop.git")]
    [InlineData("shop")]
    [InlineData("")]
    [InlineData(null)]
    public void AnAddressThatNamesNoRepository_IsRefused(string text) => GitAddress.TryRead(text, out _).ShouldBeFalse();

    [Theory]
    [InlineData("140.82.112.3", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("2606:50c0::1", true)]
    [InlineData("::ffff:140.82.112.3", true)]
    [InlineData("64:ff9b::8c52:7003", true)]   // how a server with IPv6 alone reaches 140.82.112.3
    [InlineData("10.0.0.5", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("0.1.2.3", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("240.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd12::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:10.0.0.5", false)]
    [InlineData("64:ff9b::a00:5", false)]
    [InlineData("64:ff9b:1::a00:5", false)]
    [InlineData("2002:a00:5::1", false)]
    [InlineData("2001::1", false)]
    [InlineData("2001:db8::1", false)]
    public async Task APublicSource_ReachesPublicAddressesOnly(string address, bool expected)
    {
        var preparing = () => PreparePublicAsync(new GitSourceSetting(), "140.82.112.4", address);

        if (expected) (await preparing()).Resolve.ShouldContain(address);
        else (await Should.ThrowAsync<GitSourceException>(preparing)).Kind.ShouldBe(GitSourceErrorKind.HostNotPublic);
    }

    [Fact]
    public async Task APublicSource_AnswersAboutAnUnknownNameAsAboutOneInsideTheNetwork()
    {
        var inside = await Should.ThrowAsync<GitSourceException>(() => PreparePublicAsync(new GitSourceSetting(), "10.0.0.5"));
        var unknown = await Should.ThrowAsync<GitSourceException>(() => GitConnectionPolicy.PrepareAsync(new Uri("https://git.example.com/a"), true, new GitSourceSetting(), (_, _) => throw new SocketException(), CancellationToken.None));

        inside.Message.ShouldBe("Squid found no public address for git.example.com. If it is inside your network, or this server gets an address of a proxy for every host, an administrator can list it in GitSource:TrustedHosts.");
        unknown.Message.ShouldBe(inside.Message);
        unknown.Kind.ShouldBe(inside.Kind);
    }

    [Fact]
    public async Task APublicSource_ReachesAHostAnAdministratorTrusts() => (await PreparePublicAsync(new GitSourceSetting { TrustedHosts = ["git.example.com"] }, "10.0.0.5")).UseProxy.ShouldBeTrue();

    private static Task<GitProcessOptions> PreparePublicAsync(GitSourceSetting setting, params string[] addresses)
        => GitConnectionPolicy.PrepareAsync(new Uri("https://git.example.com/a"), true, setting, (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()), CancellationToken.None);

    private static Task<GitProcessOptions> PrepareAsync(string url, GitSourceSetting setting, params string[] addresses)
        => GitConnectionPolicy.PrepareAsync(new Uri(url), false, setting, (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray()), CancellationToken.None);
}
