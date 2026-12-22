using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Git;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.UnitTests.Services.Git;
using Xunit;

namespace Squid.UnitTests.Services.ProjectTriggers;

[Collection(GitHttpsServerCollection.Name)]
public class GitRepositoryClientTests(GitHttpsServer server)
{
    private readonly Mock<IGitRemoteReader> _reader = new(MockBehavior.Strict);

    [Theory]
    [InlineData("file:///tmp/repository", "main")]
    [InlineData("http://example.com/repository", "main")]
    [InlineData("https://user:secret@example.com/repository", "main")]
    [InlineData("https://example.com/repository?secret=value", "main")]
    [InlineData("https://example.com/repository#fragment", "main")]
    [InlineData("https://example.com/repository", "--upload-pack=bad")]
    [InlineData("https://example.com/repository", "main:other")]
    public async Task ValidationRejectsUnsafeInputs(string url, string branch)
    {
        var accounts = new Mock<IDeploymentAccountDataProvider>(MockBehavior.Strict);
        var client = new GitRepositoryClient(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser(), _reader.Object);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.ValidateAsync(new(url, branch, null, 1), default));
        Assert.Equal("Git repository could not be read.", exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task AnonymousValidationDoesNotAccessAccountsOrNetwork()
    {
        var client = new GitRepositoryClient(new Mock<IDeploymentAccountDataProvider>(MockBehavior.Strict).Object, Mock.Of<IAuthorizationService>(), new InternalUser(), _reader.Object);
        await client.ValidateAsync(new("https://does-not-exist.invalid/repository", "main", null, 1), default);
    }

    [Theory]
    [InlineData(2, AccountType.UsernamePassword, null)]
    [InlineData(1, AccountType.Token, null)]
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
        var client = new GitRepositoryClient(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser(), _reader.Object);
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.ValidateAsync(new("https://example.com/repository", "main", 7, 1), default));
        Assert.Equal("Git repository could not be read.", exception.Message);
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
        var client = new GitRepositoryClient(accounts.Object, authorization.Object, user.Object, _reader.Object);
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
        Assert.Empty(baseline.ChangedPaths);
        Assert.False(baseline.BaselineReset);

        repository.Git("mv", "--", "old name.txt", "new name.txt");
        repository.Git("rm", "--", "deleted.txt");
        var head = repository.CommitIndex("second");

        var changed = await client.ReadAsync(request, baseline.Commit, default);
        Assert.Equal(head, changed.Commit);
        Assert.Equal(new[] { "deleted.txt", "new name.txt", "old name.txt" }, changed.ChangedPaths);
        Assert.False(changed.BaselineReset);
    }

    [Fact]
    public async Task Read_WhenBranchIsMissing_DoesNotFollowATagOfTheSameName()
    {
        var name = $"tag-only-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("file.txt", "content"));
        repository.Git("tag", "target");
        var request = new GitRepositoryReadRequest($"{server.Url}/{name}.git", "target", null, 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateHttpsClient().ReadAsync(request, null, default));

        Assert.Equal("Git repository could not be read.", error.Message);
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
        Assert.Empty(snapshot.ChangedPaths);
        Assert.True(snapshot.BaselineReset);
    }

    [Fact]
    public async Task CancellationIsPreserved()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var client = new GitRepositoryClient(Mock.Of<IDeploymentAccountDataProvider>(), Mock.Of<IAuthorizationService>(), new InternalUser(), _reader.Object);
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => client.ReadAsync(new("https://example.com/repository", "main", null, 1), null, cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    private static GitRepositoryClient CreateHttpsClient() => new(Mock.Of<IDeploymentAccountDataProvider>(), Mock.Of<IAuthorizationService>(), new InternalUser(),
        new GitRemoteReader(new GitSourceSetting { TrustedHosts = ["localhost"] }));
}
