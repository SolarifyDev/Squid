using System.IO;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Message.Enums;
using Xunit;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class GitRepositoryClientTests
{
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
        var client = new GitRepositoryClient(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser());
        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.ValidateAsync(new(url, branch, null, 1), default));
        Assert.Equal("Git repository could not be read.", exception.Message);
        Assert.Null(exception.InnerException);
    }

    [Fact]
    public async Task AnonymousValidationDoesNotAccessAccountsOrNetwork()
    {
        var client = new GitRepositoryClient(new Mock<IDeploymentAccountDataProvider>(MockBehavior.Strict).Object, Mock.Of<IAuthorizationService>(), new InternalUser());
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
        var client = new GitRepositoryClient(accounts.Object, Mock.Of<IAuthorizationService>(), new InternalUser());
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
        var client = new GitRepositoryClient(accounts.Object, authorization.Object, user.Object);
        var exception = await Assert.ThrowsAsync<PermissionDeniedException>(() => client.ValidateAsync(new("https://example.com/repository", "main", 7, 1), default));
        Assert.Equal(Permission.AccountView, exception.Permission);
        await Assert.ThrowsAsync<PermissionDeniedException>(() => client.ReadAsync(new("https://example.com/repository", "main", 7, 1), null, default));
        authorization.VerifyAll();
        accounts.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RealGitDiffIncludesDeletedAndBothRenamedPaths()
    {
        var directory = Directory.CreateTempSubdirectory("squid-git-test-").FullName;
        try
        {
            async Task<string> Git(params string[] arguments) => (await GitRepositoryClient.RunGitAsync(directory, arguments, null, default)).Output.Trim();
            await Git("init", "--template=");
            await File.WriteAllTextAsync(Path.Combine(directory, "old name.txt"), "original");
            await File.WriteAllTextAsync(Path.Combine(directory, "deleted.txt"), "deleted");
            await Git("add", "--", ".");
            await Git("-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "first");
            var previous = await Git("rev-parse", "HEAD");
            File.Move(Path.Combine(directory, "old name.txt"), Path.Combine(directory, "new name.txt"));
            File.Delete(Path.Combine(directory, "deleted.txt"));
            await Git("add", "--all");
            await Git("-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-m", "second");
            var diff = await GitRepositoryClient.RunGitAsync(directory, ["diff", "--name-only", "-z", "--no-renames", previous, "HEAD", "--"], null, default);
            Assert.Equal(new[] { "deleted.txt", "new name.txt", "old name.txt" }, diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries));
            await Assert.ThrowsAsync<InvalidOperationException>(() => GitRepositoryClient.RunGitAsync(directory, ["fetch", "--", directory, "HEAD"], null, default));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CancellationIsPreserved()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var client = new GitRepositoryClient(Mock.Of<IDeploymentAccountDataProvider>(), Mock.Of<IAuthorizationService>(), new InternalUser());
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() => client.ReadAsync(new("https://example.com/repository", "main", null, 1), null, cancellation.Token));
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }
}
