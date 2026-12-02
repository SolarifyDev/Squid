using System.Linq;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Events;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Deployments.Account;

public class DeploymentAccountServiceTests
{
    private readonly Mock<IDeploymentAccountDataProvider> _dataProvider = new();
    private readonly Mock<IDocumentChangeAnnotator> _annotator = new();
    private readonly Mock<ISpaceReferenceValidator> _spaceReferences = new();
    private readonly DeploymentAccountService _sut;

    public DeploymentAccountServiceTests()
    {
        _sut = new DeploymentAccountService(_dataProvider.Object, _spaceReferences.Object, _annotator.Object);
    }

    private DeploymentAccount GivenStored(AccountType type, object credentials, string name = "Acc", string environmentIds = null)
    {
        var existing = new DeploymentAccount { Id = 1, SpaceId = 1, Name = name, AccountType = type, Credentials = DeploymentAccountCredentialsConverter.Serialize(credentials), EnvironmentIds = environmentIds };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DeploymentAccount> { existing });

        return existing;
    }

    private IReadOnlyList<DocumentFieldChange> CapturedChanges()
    {
        var invocation = _annotator.Invocations.ShouldHaveSingleItem();

        return (IReadOnlyList<DocumentFieldChange>)invocation.Arguments[1];
    }

    // ========================================================================
    // Same-space environment references
    // ========================================================================

    [Fact]
    public async Task Create_ChecksEveryEnvironmentInTheCommandSpace()
    {
        var command = new CreateDeploymentAccountCommand { SpaceId = 3, Name = "A", AccountType = AccountType.Token, EnvironmentIds = [5, 6] };

        await _sut.CreateAsync(command, CancellationToken.None);

        _spaceReferences.Verify(v => v.EnsureInSpaceAsync(3, ResourceKind.Environment, command.EnvironmentIds, It.Is<IEnumerable<int>>(stored => !stored.Any()), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(new[] { 8, 10 })]
    [InlineData(null)]   // no list keeps the stored one: nothing is added
    public async Task Update_ChecksAgainstTheStoredSpace_KeepingTheStoredEnvironments(int[] environmentIds)
    {
        var stored = GivenStored(AccountType.Token, new TokenCredentials { Token = "t" }, environmentIds: "[8,9]");
        stored.SpaceId = 3;
        var command = new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 99, EnvironmentIds = environmentIds?.ToList() };

        await _sut.UpdateAsync(command, CancellationToken.None);

        _spaceReferences.Verify(v => v.EnsureInSpaceAsync(3, ResourceKind.Environment, command.EnvironmentIds, It.Is<IEnumerable<int>>(ids => ids.SequenceEqual(new[] { 8, 9 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusedEnvironments_WriteNothing(bool isCreate)
    {
        GivenStored(AccountType.Token, new TokenCredentials { Token = "t" });
        _spaceReferences.Setup(v => v.EnsureInSpaceAsync(It.IsAny<int>(), It.IsAny<ResourceKind>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReferencesOutsideSpaceException(1, ResourceKind.Environment, [20]));

        Func<Task> write = isCreate ? () => _sut.CreateAsync(new CreateDeploymentAccountCommand { SpaceId = 1, Name = "A", AccountType = AccountType.Token, EnvironmentIds = [20] }, CancellationToken.None) : () => _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, EnvironmentIds = [20] }, CancellationToken.None);

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(write);

        _dataProvider.Verify(p => p.AddAccountAsync(It.IsAny<DeploymentAccount>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataProvider.Verify(p => p.UpdateAccountAsync(It.IsAny<DeploymentAccount>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========================================================================
    // CreateAsync
    // ========================================================================

    [Fact]
    public async Task Create_TokenWithCamelCaseInput_SavesCredentials()
    {
        var command = new CreateDeploymentAccountCommand
        {
            SpaceId = 1,
            Name = "K8s Token",
            AccountType = AccountType.Token,
            Credentials = JsonDocument.Parse("""{"token":"eyJhbGciOi..."}""").RootElement
        };

        DeploymentAccount saved = null;
        _dataProvider.Setup(p => p.AddAccountAsync(It.IsAny<DeploymentAccount>(), true, It.IsAny<CancellationToken>()))
            .Callback<DeploymentAccount, bool, CancellationToken>((a, _, _) => saved = a)
            .ReturnsAsync((DeploymentAccount a, bool _, CancellationToken _) => a);

        var result = await _sut.CreateAsync(command, CancellationToken.None);

        saved.ShouldNotBeNull();
        saved.Credentials.ShouldNotBeNullOrEmpty();

        var restored = DeploymentAccountCredentialsConverter.Deserialize(AccountType.Token, saved.Credentials);
        var creds = restored.ShouldBeOfType<TokenCredentials>();
        creds.Token.ShouldBe("eyJhbGciOi...");

        var summary = result.DeploymentAccount.Credentials.ShouldBeOfType<TokenCredentialsSummary>();
        summary.TokenHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task Create_UsernamePasswordWithCamelCaseInput_SavesCredentials()
    {
        var command = new CreateDeploymentAccountCommand
        {
            SpaceId = 1,
            Name = "SSH Account",
            AccountType = AccountType.UsernamePassword,
            Credentials = JsonDocument.Parse("""{"username":"admin","password":"secret"}""").RootElement
        };

        DeploymentAccount saved = null;
        _dataProvider.Setup(p => p.AddAccountAsync(It.IsAny<DeploymentAccount>(), true, It.IsAny<CancellationToken>()))
            .Callback<DeploymentAccount, bool, CancellationToken>((a, _, _) => saved = a)
            .ReturnsAsync((DeploymentAccount a, bool _, CancellationToken _) => a);

        var result = await _sut.CreateAsync(command, CancellationToken.None);

        var restored = DeploymentAccountCredentialsConverter.Deserialize(AccountType.UsernamePassword, saved.Credentials);
        var creds = restored.ShouldBeOfType<UsernamePasswordCredentials>();
        creds.Username.ShouldBe("admin");
        creds.Password.ShouldBe("secret");

        var summary = result.DeploymentAccount.Credentials.ShouldBeOfType<UsernamePasswordCredentialsSummary>();
        summary.Username.ShouldBe("admin");
        summary.PasswordHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task Create_NullCredentials_SavesNullCredentials()
    {
        var command = new CreateDeploymentAccountCommand
        {
            SpaceId = 1,
            Name = "Empty Account",
            AccountType = AccountType.Token,
            Credentials = null
        };

        DeploymentAccount saved = null;
        _dataProvider.Setup(p => p.AddAccountAsync(It.IsAny<DeploymentAccount>(), true, It.IsAny<CancellationToken>()))
            .Callback<DeploymentAccount, bool, CancellationToken>((a, _, _) => saved = a)
            .ReturnsAsync((DeploymentAccount a, bool _, CancellationToken _) => a);

        var result = await _sut.CreateAsync(command, CancellationToken.None);

        saved.Credentials.ShouldBeNull();

        var summary = result.DeploymentAccount.Credentials.ShouldBeOfType<TokenCredentialsSummary>();
        summary.TokenHasValue.ShouldBeFalse();
    }

    // ========================================================================
    // UpdateAsync
    // ========================================================================

    [Fact]
    public async Task Update_WithNewCredentials_ReplacesExisting()
    {
        var existing = new DeploymentAccount
        {
            Id = 1, SpaceId = 1, Name = "Old", AccountType = AccountType.Token,
            Credentials = DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "old-token" })
        };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAccount> { existing });

        var command = new UpdateDeploymentAccountCommand
        {
            Id = 1, SpaceId = 1, Name = "Updated", AccountType = AccountType.Token,
            Credentials = JsonDocument.Parse("""{"token":"new-token"}""").RootElement
        };

        await _sut.UpdateAsync(command, CancellationToken.None);

        var restored = DeploymentAccountCredentialsConverter.Deserialize(AccountType.Token, existing.Credentials);
        var creds = restored.ShouldBeOfType<TokenCredentials>();
        creds.Token.ShouldBe("new-token");
    }

    [Fact]
    public async Task Update_NullCredentials_PreservesExisting()
    {
        var originalJson = DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "keep-me" });
        var existing = new DeploymentAccount
        {
            Id = 1, SpaceId = 1, Name = "Old", AccountType = AccountType.Token,
            Credentials = originalJson
        };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAccount> { existing });

        var command = new UpdateDeploymentAccountCommand
        {
            Id = 1, SpaceId = 1, Name = "Renamed", AccountType = AccountType.Token,
            Credentials = null
        };

        await _sut.UpdateAsync(command, CancellationToken.None);

        existing.Credentials.ShouldBe(originalJson);
        existing.Name.ShouldBe("Renamed");
    }

    [Fact]
    public async Task Update_NotFound_Throws()
    {
        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAccount>());

        var command = new UpdateDeploymentAccountCommand { Id = 99, AccountType = AccountType.Token };

        await Should.ThrowAsync<Exception>(() => _sut.UpdateAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task Update_EnvironmentIds_UpdatesWhenProvided()
    {
        var existing = new DeploymentAccount
        {
            Id = 1, SpaceId = 1, Name = "Acc", AccountType = AccountType.Token,
            Credentials = DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "t" }),
            EnvironmentIds = "[1,2]"
        };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAccount> { existing });

        var command = new UpdateDeploymentAccountCommand
        {
            Id = 1, SpaceId = 1, Name = "Acc", AccountType = AccountType.Token,
            EnvironmentIds = new List<int> { 3, 4 }
        };

        await _sut.UpdateAsync(command, CancellationToken.None);

        existing.EnvironmentIds.ShouldBe("[3,4]");
    }

    [Fact]
    public async Task Update_NullEnvironmentIds_PreservesExisting()
    {
        var existing = new DeploymentAccount
        {
            Id = 1, SpaceId = 1, Name = "Acc", AccountType = AccountType.Token,
            Credentials = DeploymentAccountCredentialsConverter.Serialize(new TokenCredentials { Token = "t" }),
            EnvironmentIds = "[1,2]"
        };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DeploymentAccount> { existing });

        var command = new UpdateDeploymentAccountCommand
        {
            Id = 1, SpaceId = 1, Name = "Acc", AccountType = AccountType.Token,
            EnvironmentIds = null
        };

        await _sut.UpdateAsync(command, CancellationToken.None);

        existing.EnvironmentIds.ShouldBe("[1,2]");
    }

    [Fact]
    public async Task Update_PartialCredentials_KeepsTheStoredSecret()
    {
        var existing = GivenStored(AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "admin", Password = "stored-secret" });

        var result = await _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, AccountType = AccountType.UsernamePassword, Credentials = JsonDocument.Parse("""{"username":"ops","password":""}""").RootElement }, CancellationToken.None);

        var stored = DeploymentAccountCredentialsConverter.Deserialize(AccountType.UsernamePassword, existing.Credentials).ShouldBeOfType<UsernamePasswordCredentials>();
        stored.Username.ShouldBe("ops");
        stored.Password.ShouldBe("stored-secret");
        result.DeploymentAccount.Credentials.ShouldBeOfType<UsernamePasswordCredentialsSummary>().PasswordHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task Update_ClearCredentialFields_EmptiesTheSecret()
    {
        var existing = GivenStored(AccountType.SshKeyPair, new SshKeyPairCredentials { Username = "u", PrivateKeyFile = "KEY", PrivateKeyPassphrase = "pp" });

        await _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, AccountType = AccountType.SshKeyPair, ClearCredentialFields = new List<string> { "privateKeyPassphrase" } }, CancellationToken.None);

        var stored = DeploymentAccountCredentialsConverter.Deserialize(AccountType.SshKeyPair, existing.Credentials).ShouldBeOfType<SshKeyPairCredentials>();
        stored.PrivateKeyPassphrase.ShouldBeNull();
        stored.PrivateKeyFile.ShouldBe("KEY");
    }

    [Fact]
    public async Task Update_NameAndTypeLeftOut_KeepsThem()
    {
        var existing = GivenStored(AccountType.Token, new TokenCredentials { Token = "t" }, name: "Keep me");

        await _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, EnvironmentIds = new List<int> { 5 } }, CancellationToken.None);

        existing.Name.ShouldBe("Keep me");
        existing.AccountType.ShouldBe(AccountType.Token);
        existing.EnvironmentIds.ShouldBe("[5]");
    }

    [Fact]
    public async Task Update_TypeChangeWithoutFullCredentials_IsRejected_AndNothingIsSaved()
    {
        GivenStored(AccountType.Token, new TokenCredentials { Token = "t" });

        await Should.ThrowAsync<FluentValidation.ValidationException>(() => _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, AccountType = AccountType.UsernamePassword, Credentials = JsonDocument.Parse("""{"username":"u"}""").RootElement }, CancellationToken.None));

        _dataProvider.Verify(p => p.UpdateAccountAsync(It.IsAny<DeploymentAccount>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_DescribesEachChangedField_WithSecretsMasked()
    {
        var existing = GivenStored(AccountType.UsernamePassword, new UsernamePasswordCredentials { Username = "admin", Password = "old-secret" }, name: "Old");

        await _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, Name = "New", AccountType = AccountType.UsernamePassword, Credentials = JsonDocument.Parse("""{"password":"new-secret"}""").RootElement }, CancellationToken.None);

        _annotator.Invocations.ShouldHaveSingleItem().Arguments[0].ShouldBeSameAs(existing);

        var changes = CapturedChanges();
        changes.Select(c => c.Field).ShouldBe(new[] { "Name", "Credentials.Password" }, ignoreOrder: true);
        changes.ShouldContain(c => c.Field == "Name" && c.OldValue == "Old" && c.NewValue == "New");

        var secret = changes.Single(c => c.Field == "Credentials.Password");
        secret.IsSecret.ShouldBeTrue();
        secret.OldValue.ShouldBeNull();
        secret.NewValue.ShouldBeNull();
    }

    [Fact]
    public async Task Update_TypeChange_RecordsTheCredentialsAsReplaced_WithoutValues()
    {
        GivenStored(AccountType.Token, new TokenCredentials { Token = "old-token" });

        await _sut.UpdateAsync(new UpdateDeploymentAccountCommand { Id = 1, SpaceId = 1, AccountType = AccountType.UsernamePassword, Credentials = JsonDocument.Parse("""{"username":"u","password":"p"}""").RootElement }, CancellationToken.None);

        var changes = CapturedChanges();
        changes.ShouldContain(c => c.Field == "AccountType" && c.OldValue == "Token" && c.NewValue == "UsernamePassword");
        changes.ShouldContain(c => c.Field == "Credentials" && c.IsSecret && c.OldValue == null && c.NewValue == null);
    }

    [Fact]
    public void BuildCredentialsSummary_AwsRole_ShowsAccessKeyRoleArnAndPresenceOfSecrets()
    {
        var creds = new AwsRoleCredentials { AccessKey = "AKIA1", SecretKey = "sk", RoleArn = "arn:aws:iam::1:role/deploy", SessionDuration = "3600", ExternalId = "ext" };

        var summary = DeploymentAccountService.BuildCredentialsSummary(AccountType.AmazonWebServicesRoleAccount, creds).ShouldBeOfType<AwsRoleCredentialsSummary>();

        summary.AccessKey.ShouldBe("AKIA1");
        summary.SecretKeyHasValue.ShouldBeTrue();
        summary.RoleArn.ShouldBe("arn:aws:iam::1:role/deploy");
        summary.SessionDuration.ShouldBe("3600");
        summary.ExternalIdHasValue.ShouldBeTrue();
    }

    [Fact]
    public void BuildCredentialsSummary_AwsRoleWithoutOptionalSecrets_ReportsTheirAbsence()
    {
        var summary = DeploymentAccountService.BuildCredentialsSummary(AccountType.AmazonWebServicesRoleAccount, new AwsRoleCredentials { AccessKey = "AKIA1" }).ShouldBeOfType<AwsRoleCredentialsSummary>();

        summary.SecretKeyHasValue.ShouldBeFalse();
        summary.ExternalIdHasValue.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildCredentialsSummary_AwsOidc_ShowsRoleArnAndTokenPresence(bool hasToken)
    {
        var creds = new AwsOidcCredentials { RoleArn = "arn:aws:iam::1:role/oidc", WebIdentityToken = hasToken ? "jwt" : null };

        var summary = DeploymentAccountService.BuildCredentialsSummary(AccountType.AmazonWebServicesOidcAccount, creds).ShouldBeOfType<AwsOidcCredentialsSummary>();

        summary.RoleArn.ShouldBe("arn:aws:iam::1:role/oidc");
        summary.WebIdentityTokenHasValue.ShouldBe(hasToken);
    }

    [Fact]
    public void BuildCredentialsSummary_AwsStatic_IsUnchanged()
    {
        var summary = DeploymentAccountService.BuildCredentialsSummary(AccountType.AmazonWebServicesAccount, new AwsCredentials { AccessKey = "AKIA2", SecretKey = "sk" }).ShouldBeOfType<AwsCredentialsSummary>();

        summary.AccessKey.ShouldBe("AKIA2");
        summary.SecretKeyHasValue.ShouldBeTrue();
    }

    [Fact]
    public async Task Delete_AccountStillUsed_IsRefused_AndNothingIsDeleted()
    {
        var finder = new Mock<Squid.Core.Services.Deployments.Usage.IResourceUsageFinder>();
        var sut = new DeploymentAccountService(_dataProvider.Object, _spaceReferences.Object, usageFinder: finder.Object);
        var usage = new Squid.Message.Models.Deployments.Usage.ResourceUsage { ResourceId = 1, UsedByKind = "deployment target", UsedById = 9, UsedByName = "k8s" };

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DeploymentAccount> { new() { Id = 1, Name = "a" }, new() { Id = 2, Name = "b" } });
        finder.Setup(f => f.FindAccountUsagesAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Count == 2 && ids.Contains(1) && ids.Contains(2)), It.IsAny<CancellationToken>())).ReturnsAsync(new List<Squid.Message.Models.Deployments.Usage.ResourceUsage> { usage });

        var ex = await Should.ThrowAsync<Squid.Core.Services.Deployments.Account.Exceptions.DeploymentAccountInUseException>(() => sut.DeleteAsync(new DeleteDeploymentAccountsCommand { Ids = new List<int> { 1, 2 } }, CancellationToken.None));

        ex.Usages.ShouldHaveSingleItem().ShouldBe(usage);
        _dataProvider.Verify(p => p.DeleteAccountsAsync(It.IsAny<List<DeploymentAccount>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_AccountNotUsed_IsDeleted()
    {
        var finder = new Mock<Squid.Core.Services.Deployments.Usage.IResourceUsageFinder>();
        var sut = new DeploymentAccountService(_dataProvider.Object, _spaceReferences.Object, usageFinder: finder.Object);

        _dataProvider.Setup(p => p.GetAccountsByIdsAsync(It.IsAny<List<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<DeploymentAccount> { new() { Id = 1 } });
        finder.Setup(f => f.FindAccountUsagesAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<Squid.Message.Models.Deployments.Usage.ResourceUsage>());

        await sut.DeleteAsync(new DeleteDeploymentAccountsCommand { Ids = new List<int> { 1 } }, CancellationToken.None);

        _dataProvider.Verify(p => p.DeleteAccountsAsync(It.Is<List<DeploymentAccount>>(l => l.Count == 1), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ========================================================================
    // BuildCredentialsSummary
    // ========================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildCredentialsSummary_Token_ReturnsSummary(bool hasToken)
    {
        var creds = new TokenCredentials { Token = hasToken ? "my-token" : null };

        var result = DeploymentAccountService.BuildCredentialsSummary(AccountType.Token, creds);

        var summary = result.ShouldBeOfType<TokenCredentialsSummary>();
        summary.TokenHasValue.ShouldBe(hasToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildCredentialsSummary_AzureServicePrincipal_ReturnsSummary(bool hasKey)
    {
        var creds = new AzureServicePrincipalCredentials
        {
            SubscriptionNumber = "sub-1", ClientId = "cid-1", TenantId = "tid-1",
            Key = hasKey ? "secret" : null
        };

        var result = DeploymentAccountService.BuildCredentialsSummary(AccountType.AzureServicePrincipal, creds);

        var summary = result.ShouldBeOfType<AzureServicePrincipalCredentialsSummary>();
        summary.SubscriptionNumber.ShouldBe("sub-1");
        summary.ClientId.ShouldBe("cid-1");
        summary.TenantId.ShouldBe("tid-1");
        summary.KeyHasValue.ShouldBe(hasKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildCredentialsSummary_AzureOidc_ReturnsSummary(bool hasJwt)
    {
        var creds = new AzureOidcCredentials
        {
            SubscriptionNumber = "sub-1", ClientId = "cid-1", TenantId = "tid-1",
            Jwt = hasJwt ? "token" : null
        };

        var result = DeploymentAccountService.BuildCredentialsSummary(AccountType.AzureOidc, creds);

        var summary = result.ShouldBeOfType<AzureOidcCredentialsSummary>();
        summary.SubscriptionNumber.ShouldBe("sub-1");
        summary.ClientId.ShouldBe("cid-1");
        summary.TenantId.ShouldBe("tid-1");
        summary.JwtHasValue.ShouldBe(hasJwt);
    }

    [Fact]
    public void BuildCredentialsSummary_NullCredentials_TokenHasValueFalse()
    {
        var result = DeploymentAccountService.BuildCredentialsSummary(AccountType.Token, null);

        var summary = result.ShouldBeOfType<TokenCredentialsSummary>();
        summary.TokenHasValue.ShouldBeFalse();
    }

    // ========================================================================
    // SerializeEnvironmentIds / DeserializeEnvironmentIds
    // ========================================================================

    [Fact]
    public void SerializeEnvironmentIds_WithValues_SerializesCorrectly()
    {
        DeploymentAccountService.SerializeEnvironmentIds(new List<int> { 1, 3, 5 }).ShouldBe("[1,3,5]");
    }

    [Fact]
    public void SerializeEnvironmentIds_EmptyList_ReturnsNull()
    {
        DeploymentAccountService.SerializeEnvironmentIds(new List<int>()).ShouldBeNull();
    }

    [Fact]
    public void SerializeEnvironmentIds_Null_ReturnsNull()
    {
        DeploymentAccountService.SerializeEnvironmentIds(null).ShouldBeNull();
    }

    [Fact]
    public void DeserializeEnvironmentIds_ValidJson_ReturnsIds()
    {
        DeploymentAccountService.DeserializeEnvironmentIds("[1,3,5]").ShouldBe(new List<int> { 1, 3, 5 });
    }

    [Fact]
    public void DeserializeEnvironmentIds_EmptyString_ReturnsEmptyList()
    {
        DeploymentAccountService.DeserializeEnvironmentIds(string.Empty).ShouldBeEmpty();
    }

    [Fact]
    public void DeserializeEnvironmentIds_Null_ReturnsEmptyList()
    {
        DeploymentAccountService.DeserializeEnvironmentIds(null).ShouldBeEmpty();
    }

    [Fact]
    public void DeserializeEnvironmentIds_MalformedJson_ReturnsEmptyList()
    {
        DeploymentAccountService.DeserializeEnvironmentIds("not-json").ShouldBeEmpty();
    }
}
