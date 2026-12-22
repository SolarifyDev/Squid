using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;

namespace Squid.IntegrationTests.Services.Git;

public class GitCredentialResolverTests : IntegrationTestBase<GitCredentialResolverTests>
{
    private const int SpaceId = 1;

    public GitCredentialResolverTests() : base("GitCredentialResolver", "squid_it_git_credential_resolver") { }

    [Theory]
    [InlineData(AccountType.Token, "oauth2:s3cret")]
    [InlineData(AccountType.UsernamePassword, "deploy:s3cret")]
    public async Task AnAccountOfTheSpace_GivesItsDecryptedCredential(AccountType type, string expected)
    {
        var id = await AddAccountAsync(type, SpaceId, null).ConfigureAwait(false);

        var credential = await ResolveAsync(id, SpaceId, new InternalUser()).ConfigureAwait(false);

        credential.AuthorizationHeader.ShouldBe("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(expected)));
    }

    [Theory]
    [InlineData(AccountType.Token, 2, null)]
    [InlineData(AccountType.Token, SpaceId, "[3]")]
    [InlineData(AccountType.AmazonWebServicesAccount, SpaceId, null)]
    public async Task AnAccountThatIsNotForThis_IsRefused(AccountType type, int accountSpaceId, string environmentIds)
    {
        var id = await AddAccountAsync(type, accountSpaceId, environmentIds).ConfigureAwait(false);

        await ShouldBeUnusableAsync(id).ConfigureAwait(false);
    }

    [Fact]
    public async Task AnAccountThatDoesNotExist_IsRefused() => await ShouldBeUnusableAsync(999_999).ConfigureAwait(false);

    [Fact]
    public async Task ACallerWithoutAccountView_GetsNoCredential()
    {
        var id = await AddAccountAsync(AccountType.Token, SpaceId, null).ConfigureAwait(false);

        await Should.ThrowAsync<PermissionDeniedException>(() => ResolveAsync(id, SpaceId, new PlainUser(424242))).ConfigureAwait(false);
        await Should.ThrowAsync<PermissionDeniedException>(() => ResolveAsync(id, SpaceId, new PlainUser(null))).ConfigureAwait(false);
    }

    [Fact]
    public async Task TheReaderAndTheWriter_AreRegistered()
        => await Run<ILifetimeScope>(scope =>
        {
            scope.Resolve<IGitRemoteReader>().ShouldNotBeNull();
            scope.Resolve<IGitSnapshotWriter>().ShouldNotBeNull();

            return Task.CompletedTask;
        }).ConfigureAwait(false);

    private async Task ShouldBeUnusableAsync(int id)
        => (await Should.ThrowAsync<GitSourceException>(() => ResolveAsync(id, SpaceId, new InternalUser())).ConfigureAwait(false)).Kind.ShouldBe(GitSourceErrorKind.AccountUnusable);

    private async Task<GitCredential> ResolveAsync(int id, int spaceId, ICurrentUser user)
    {
        GitCredential credential = null;

        await Run<IGitCredentialResolver>(async resolver => credential = await resolver.ResolveAsync(id, spaceId, CancellationToken.None).ConfigureAwait(false),
            builder => builder.RegisterInstance(user).As<ICurrentUser>()).ConfigureAwait(false);

        return credential;
    }

    private async Task<int> AddAccountAsync(AccountType type, int spaceId, string environmentIds)
    {
        object credentials = type switch
        {
            AccountType.Token => new TokenCredentials { Token = "s3cret" },
            AccountType.UsernamePassword => new UsernamePasswordCredentials { Username = "deploy", Password = "s3cret" },
            _ => new AwsCredentials { AccessKey = "key", SecretKey = "s3cret" }
        };

        var account = new DeploymentAccount { SpaceId = spaceId, Name = $"git-{Guid.NewGuid():N}", Slug = $"git-{Guid.NewGuid():N}", AccountType = type, EnvironmentIds = environmentIds, Credentials = DeploymentAccountCredentialsConverter.Serialize(credentials) };

        await Run<IDeploymentAccountDataProvider>(async accounts => await accounts.AddAccountAsync(account).ConfigureAwait(false)).ConfigureAwait(false);

        return account.Id;
    }

    private sealed class PlainUser(int? id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => "plain";
        public bool IsInternal => false;
    }
}
