using Microsoft.Extensions.Configuration;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.UnitTests.Services.Git;
using Xunit;

namespace Squid.UnitTests.Services.ProjectTriggers;

[Collection(GitHttpsServerCollection.Name)]
public class GitRepositoryClientTests(GitHttpsServer server)
{
    private readonly GitSourceSetting _setting = new() { CredentialOrigins = { [7] = ["https://example.com"] } };
    private readonly Mock<IGitRemoteReader> _reader = new(MockBehavior.Strict);
    private readonly Mock<IGitCredentialResolver> _credentials = new(MockBehavior.Strict);

    [Theory]
    [InlineData("file:///tmp/repository", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("http://example.com/repository", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("https://user:secret@example.com/repository", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("https://example.com/repository?secret=value", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("https://example.com/repository#fragment", "main", GitSourceErrorKind.InvalidUrl)]
    [InlineData("https://example.com/repository", "--upload-pack=bad", GitSourceErrorKind.InvalidReference)]
    [InlineData("https://example.com/repository", "main:other", GitSourceErrorKind.InvalidReference)]
    public async Task ValidationRejectsUnsafeInputs(string url, string branch, GitSourceErrorKind kind)
    {
        var client = new GitRepositoryClient(_reader.Object, _credentials.Object, _setting);
        var exception = await Assert.ThrowsAsync<GitSourceException>(() => client.ValidateAsync(new(url, branch, null, 1), default));
        Assert.Equal(kind, exception.Kind);
        Assert.Null(exception.InnerException);
    }

    [Theory]
    [InlineData("https://other.example.com/repo.git", 7)]
    [InlineData("https://example.com:8443/repo.git", 7)]
    [InlineData("https://example.com/repo.git", 8)]
    public async Task CredentialOriginMustBeApprovedForThisAccountBeforeValidationOrPolling(string url, int account)
    {
        _setting.TrustedHosts.Add(new Uri(url).Host);
        var client = new GitRepositoryClient(_reader.Object, _credentials.Object, _setting);
        var request = new GitRepositoryReadRequest(url, "main", account, 1);
        (await Assert.ThrowsAsync<GitSourceException>(() => client.ValidateAsync(request, default))).Kind.ShouldBe(GitSourceErrorKind.CredentialOriginDenied);
        (await Assert.ThrowsAsync<GitSourceException>(() => client.ReadAsync(request, null, default))).Kind.ShouldBe(GitSourceErrorKind.CredentialOriginDenied);
        _credentials.VerifyNoOtherCalls();
        _reader.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfiguredOriginIsMatchedAgainstTheCanonicalHttpsHostAndPort()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["GitSource:CredentialOrigins:7:0"] = "https://EXAMPLE.COM:443"
        }).Build();
        _credentials.Setup(c => c.ResolveAsync(7, 1, default)).ReturnsAsync(new GitCredential("user", "secret"));
        var client = new GitRepositoryClient(_reader.Object, _credentials.Object, new GitSourceSetting(config));
        await client.ValidateAsync(new("https://example.com/repo.git", "main", 7, 1), default);
        _credentials.VerifyAll();
    }

    [Fact]
    public async Task AnonymousValidationDoesNotAccessAccountsOrNetwork()
    {
        var client = new GitRepositoryClient(_reader.Object, _credentials.Object, _setting);
        await client.ValidateAsync(new("https://does-not-exist.invalid/repository", "main", null, 1), default);
    }

    [Theory]
    [InlineData(2, AccountType.UsernamePassword, null)]
    [InlineData(1, AccountType.SshKeyPair, null)]
    [InlineData(1, AccountType.UsernamePassword, "[1]")]
    [InlineData(1, AccountType.UsernamePassword, "malformed")]
    public async Task ValidationRejectsInappropriateAccounts(int space, AccountType type, string environments)
    {
        var accounts = new Mock<IDeploymentAccountDataProvider>();
        accounts.Setup(a => a.GetAccountByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount
        {
            SpaceId = space, AccountType = type, EnvironmentIds = environments,
            Credentials = "{\"username\":\"user\",\"password\":\"secret\"}"
        });
        var resolver = new GitCredentialResolver(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser());
        var client = new GitRepositoryClient(_reader.Object, resolver, _setting);
        var exception = await Assert.ThrowsAsync<GitSourceException>(() => client.ValidateAsync(new("https://example.com/repository", "main", 7, 1), default));
        Assert.Equal(GitSourceErrorKind.AccountUnusable, exception.Kind);
    }

    [Fact]
    public async Task ValidationRequiresAccountViewBeforeReadingCredentials()
    {
        var accounts = new Mock<IDeploymentAccountDataProvider>(MockBehavior.Strict);
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(12);
        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(a => a.EnsurePermissionAsync(It.Is<PermissionCheckRequest>(r => r.UserId == 12 && r.SpaceId == 1 && r.Permission == Permission.AccountView), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PermissionDeniedException(Permission.AccountView, "denied"));
        var client = new GitRepositoryClient(_reader.Object, new GitCredentialResolver(accounts.Object, authorization.Object, user.Object), _setting);
        var exception = await Assert.ThrowsAsync<PermissionDeniedException>(() => client.ValidateAsync(new("https://example.com/repository", "main", 7, 1), default));
        Assert.Equal(Permission.AccountView, exception.Permission);
        await Assert.ThrowsAsync<PermissionDeniedException>(() => client.ReadAsync(new("https://example.com/repository", "main", 7, 1), null, default));
        authorization.VerifyAll();
        accounts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Read_BaselinesThenReportsDeletedAndBothRenamedPaths()
    {
        var name = $"changes-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("old name.txt", "original"), ("deleted.txt", "deleted"));
        var request = new GitRepositoryReadRequest($"{server.Url}/{name}.git", "main", null, 1);
        var client = CreateHttpsClient();

        var baseline = await client.ReadAsync(request, null, default);
        Assert.Equal(repository.Git("rev-parse", "HEAD"), baseline.Commit);
        Assert.False(baseline.HasMatchingChanges);
        Assert.False(baseline.BaselineReset);

        repository.Git("mv", "--", "old name.txt", "new name.txt");
        repository.Git("rm", "--", "deleted.txt");
        var head = repository.CommitIndex("second");

        var paths = new List<string>();
        request = request with { MatchPath = path => { paths.Add(path); return path == "old name.txt"; } };
        var changed = await client.ReadAsync(request, baseline.Commit, default);
        Assert.Equal(head, changed.Commit);
        Assert.True(changed.HasMatchingChanges);
        Assert.Equal(new[] { "deleted.txt", "new name.txt", "old name.txt" }, paths);
        Assert.False(changed.BaselineReset);
    }

    [Fact]
    public async Task Read_WhenBranchIsMissing_DoesNotFollowATagOfTheSameName()
    {
        var name = $"tag-only-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("file.txt", "content"));
        repository.Git("tag", "target");
        var request = new GitRepositoryReadRequest($"{server.Url}/{name}.git", "target", null, 1);

        var error = await Assert.ThrowsAsync<GitSourceException>(() => CreateHttpsClient().ReadAsync(request, null, default));

        Assert.Equal(GitSourceErrorKind.ReferenceNotFound, error.Kind);
    }

    [Fact]
    public async Task Read_WithTokenAccount_FetchesBranchAndRefusesTheTagAfterBranchDeletion()
    {
        var name = $"private/token-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("file.txt", "first"));
        repository.Git("branch", "deploy");
        repository.Git("tag", "deploy");
        var request = new GitRepositoryReadRequest($"{server.Url}/{name}.git", "deploy", 7, 1);
        var accounts = new Mock<IDeploymentAccountDataProvider>(MockBehavior.Strict);
        accounts.Setup(a => a.GetAccountByIdAsync(7, default)).ReturnsAsync(new DeploymentAccount
        {
            SpaceId = 1, AccountType = AccountType.Token, Credentials = $"{{\"token\":\"{GitHttpsServer.Token}\"}}"
        });
        var resolver = new GitCredentialResolver(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser());
        var client = CreateHttpsClient(resolver);

        await client.ValidateAsync(request, default);
        var baseline = await client.ReadAsync(request, null, default);
        var next = repository.Commit("second", ("file.txt", "second"));
        repository.Git("branch", "-f", "deploy", next);

        var change = await client.ReadAsync(request, baseline.Commit, default);
        Assert.Equal(next, change.Commit);
        Assert.True(change.HasMatchingChanges);
        Assert.False(change.BaselineReset);

        repository.Git("branch", "-D", "deploy");
        var error = await Assert.ThrowsAsync<GitSourceException>(() => client.ReadAsync(request, next, default));
        Assert.Equal(GitSourceErrorKind.ReferenceNotFound, error.Kind);
    }

    [Fact]
    public async Task Read_WhenPreviousCommitIsOutsideBranchHistory_ResetsBaseline()
    {
        var name = $"branch-history-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("file.txt", "current"));
        var unrelated = server.Create($"other-{name}", ("other.txt", "unrelated"));
        var request = new GitRepositoryReadRequest($"{server.Url}/{name}.git", "main", null, 1);

        var snapshot = await CreateHttpsClient().ReadAsync(request, unrelated.Git("rev-parse", "HEAD"), default);

        Assert.Equal(repository.Git("rev-parse", "HEAD"), snapshot.Commit);
        Assert.False(snapshot.HasMatchingChanges);
        Assert.True(snapshot.BaselineReset);
    }

    [Fact]
    public async Task CancellationIsPreserved()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var client = new GitRepositoryClient(_reader.Object, _credentials.Object, _setting);
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => client.ReadAsync(new("https://example.com/repository", "main", null, 1), null, cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    private GitRepositoryClient CreateHttpsClient(IGitCredentialResolver resolver = null) => new(
        new GitRemoteReader(new GitSourceSetting { TrustedHosts = ["localhost"] }), resolver ?? _credentials.Object,
        new GitSourceSetting { CredentialOrigins = { [7] = [server.Url] } });
}
