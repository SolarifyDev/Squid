using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Commands.Deployments.Account;
using Squid.Core.Services.Events;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Usage;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Json;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Account;

public interface IDeploymentAccountService : IScopedDependency
{
    Task<CreateDeploymentAccountResponseData> CreateAsync(CreateDeploymentAccountCommand command, CancellationToken cancellationToken);
    Task<UpdateDeploymentAccountResponseData> UpdateAsync(UpdateDeploymentAccountCommand command, CancellationToken cancellationToken);
    Task<DeleteDeploymentAccountsResponseData> DeleteAsync(DeleteDeploymentAccountsCommand command, CancellationToken cancellationToken);
    Task<GetDeploymentAccountsResponse> GetAccountsAsync(GetDeploymentAccountsRequest request, CancellationToken cancellationToken);
    Task<ListDeploymentAccountsResponse> ListAccountsAsync(ListDeploymentAccountsRequest request, CancellationToken cancellationToken);
    Task<GetDeploymentAccountResponse> GetAccountAsync(GetDeploymentAccountRequest request, CancellationToken cancellationToken);
}

public class DeploymentAccountService(IDeploymentAccountDataProvider dataProvider, ISpaceReferenceValidator spaceReferences, IDocumentChangeAnnotator annotator = null, IResourceUsageFinder usageFinder = null) : IDeploymentAccountService
{
    public async Task<CreateDeploymentAccountResponseData> CreateAsync(CreateDeploymentAccountCommand command, CancellationToken cancellationToken)
    {
        var credentials = DeploymentAccountCredentialsConverter.Deserialize(command.AccountType, command.Credentials);

        await spaceReferences.EnsureInSpaceAsync(command.SpaceId, ResourceKind.Environment, command.EnvironmentIds, [], cancellationToken).ConfigureAwait(false);

        var entity = new DeploymentAccount
        {
            SpaceId = command.SpaceId,
            Name = command.Name,
            Slug = $"account-{Guid.NewGuid():N}",
            AccountType = command.AccountType,
            Credentials = DeploymentAccountCredentialsConverter.Serialize(credentials),
            EnvironmentIds = SerializeEnvironmentIds(command.EnvironmentIds)
        };

        await dataProvider.AddAccountAsync(entity, cancellationToken: cancellationToken).ConfigureAwait(false);

        // entity.Credentials is encrypted-at-rest by the provider on write, so build the
        // response summary from the plaintext credentials we already deserialized.
        return new CreateDeploymentAccountResponseData
        {
            DeploymentAccount = MapToDto(entity, credentials)
        };
    }

    public async Task<UpdateDeploymentAccountResponseData> UpdateAsync(UpdateDeploymentAccountCommand command, CancellationToken cancellationToken)
    {
        var entity = await LoadAccountAsync(command.Id, cancellationToken).ConfigureAwait(false);
        var before = AccountState.Of(entity);

        await spaceReferences.EnsureInSpaceAsync(entity.SpaceId, ResourceKind.Environment, command.EnvironmentIds, DeserializeEnvironmentIds(entity.EnvironmentIds), cancellationToken).ConfigureAwait(false);

        var after = ApplyEdit(before, command);

        WriteState(entity, after);
        annotator?.Annotate(entity, DescribeChanges(before, after));

        await dataProvider.UpdateAccountAsync(entity, cancellationToken: cancellationToken).ConfigureAwait(false);

        // Built from the plaintext credentials: the provider has encrypted entity.Credentials on write.
        return new UpdateDeploymentAccountResponseData
        {
            DeploymentAccount = MapToDto(entity, after.Credentials)
        };
    }

    private async Task<DeploymentAccount> LoadAccountAsync(int accountId, CancellationToken cancellationToken)
    {
        var accounts = await dataProvider.GetAccountsByIdsAsync(new List<int> { accountId }, cancellationToken).ConfigureAwait(false);

        return accounts.FirstOrDefault() ?? throw new UpdatedDeploymentAccountNotFoundException(accountId);
    }

    // An edit changes only what it sends: no name, no type (None) or no environment list keeps the stored one.
    private static AccountState ApplyEdit(AccountState before, UpdateDeploymentAccountCommand command)
    {
        var accountType = command.AccountType == AccountType.None ? before.AccountType : command.AccountType;
        var credentials = DeploymentAccountCredentialsMerger.Merge(before.AccountType, before.CredentialsJson, accountType, command.Credentials, command.ClearCredentialFields);

        return new AccountState(command.Name ?? before.Name, accountType, command.EnvironmentIds != null ? SerializeEnvironmentIds(command.EnvironmentIds) : before.EnvironmentIds, credentials);
    }

    private static void WriteState(DeploymentAccount entity, AccountState state)
    {
        entity.Name = state.Name;
        entity.AccountType = state.AccountType;
        entity.EnvironmentIds = state.EnvironmentIds;
        entity.Credentials = DeploymentAccountCredentialsConverter.Serialize(state.Credentials);
    }

    // Secrets inside the credentials are reported as changed without their values; a type change replaces the whole set.
    internal static List<DocumentFieldChange> DescribeChanges(AccountState before, AccountState after)
    {
        var changes = new[]
        {
            DocumentChangeDiff.Value(nameof(DeploymentAccount.Name), before.Name, after.Name),
            DocumentChangeDiff.Value(nameof(DeploymentAccount.AccountType), before.AccountType.ToString(), after.AccountType.ToString()),
            DocumentChangeDiff.Value(nameof(DeploymentAccount.EnvironmentIds), before.EnvironmentIds, after.EnvironmentIds)
        }.Where(c => c != null).ToList();

        if (before.AccountType != after.AccountType)
            changes.Add(new DocumentFieldChange { Field = nameof(DeploymentAccount.Credentials), IsSecret = true });
        else
            changes.AddRange(DocumentChangeDiff.Compare(before.Credentials, after.Credentials, nameof(DeploymentAccount.Credentials)));

        return changes;
    }

    internal sealed record AccountState(string Name, AccountType AccountType, string EnvironmentIds, object Credentials)
    {
        public string CredentialsJson => DeploymentAccountCredentialsConverter.Serialize(Credentials);

        // The loaded entity arrives decrypted, so its credentials are plaintext here.
        public static AccountState Of(DeploymentAccount entity) => new(entity.Name, entity.AccountType, entity.EnvironmentIds, DeploymentAccountCredentialsConverter.Deserialize(entity.AccountType, entity.Credentials));
    }

    public async Task<DeleteDeploymentAccountsResponseData> DeleteAsync(DeleteDeploymentAccountsCommand command, CancellationToken cancellationToken)
    {
        var accounts = await dataProvider.GetAccountsByIdsAsync(command.Ids, cancellationToken).ConfigureAwait(false);

        await EnsureNotInUseAsync(accounts, cancellationToken).ConfigureAwait(false);

        await dataProvider.DeleteAccountsAsync(accounts, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new DeleteDeploymentAccountsResponseData
        {
            FailIds = command.Ids.Except(accounts.Select(a => a.Id)).ToList()
        };
    }

    // The whole delete is refused when any account in it is still used, so a request never half-succeeds.
    private async Task EnsureNotInUseAsync(List<DeploymentAccount> accounts, CancellationToken cancellationToken)
    {
        if (usageFinder == null) return;

        var usages = await usageFinder.FindAccountUsagesAsync(accounts.Select(a => a.Id).ToList(), cancellationToken).ConfigureAwait(false);

        if (usages.Count > 0)
            throw new DeploymentAccountInUseException(usages);
    }

    public async Task<GetDeploymentAccountsResponse> GetAccountsAsync(GetDeploymentAccountsRequest request, CancellationToken cancellationToken)
    {
        var (count, data) = await dataProvider.GetAccountPagingAsync(
            request.SpaceId, request.PageIndex, request.PageSize, cancellationToken).ConfigureAwait(false);

        return new GetDeploymentAccountsResponse
        {
            Data = new GetDeploymentAccountsResponseData
            {
                Count = count,
                // Provider returns decrypted entities, so entity.Credentials is plaintext here.
                DeploymentAccounts = data
                    .Select(e => MapToDto(e, DeploymentAccountCredentialsConverter.Deserialize(e.AccountType, e.Credentials)))
                    .ToList()
            }
        };
    }

    public async Task<ListDeploymentAccountsResponse> ListAccountsAsync(ListDeploymentAccountsRequest request, CancellationToken cancellationToken)
    {
        var page = await dataProvider.GetAccountPageAsync(request.SpaceId!.Value, request.Skip, request.Take, cancellationToken).ConfigureAwait(false);

        return new ListDeploymentAccountsResponse { Data = new PagedResult<DeploymentAccountDto> { Items = page.Items.Select(MapStoredToDto).ToList(), TotalCount = page.TotalCount } };
    }

    public async Task<GetDeploymentAccountResponse> GetAccountAsync(GetDeploymentAccountRequest request, CancellationToken cancellationToken)
    {
        var account = await dataProvider.GetAccountByIdAsync(request.Id, cancellationToken).ConfigureAwait(false);

        if (account == null || account.SpaceId != request.SpaceId)
            throw new DeploymentAccountNotFoundException(request.Id);

        return new GetDeploymentAccountResponse { Data = MapStoredToDto(account) };
    }

    // The provider returns decrypted entities, so the stored credentials are plaintext here; the DTO carries only their summary.
    private static DeploymentAccountDto MapStoredToDto(DeploymentAccount entity) => MapToDto(entity, DeploymentAccountCredentialsConverter.Deserialize(entity.AccountType, entity.Credentials));

    private static DeploymentAccountDto MapToDto(DeploymentAccount entity, object creds)
    {
        return new DeploymentAccountDto
        {
            Id = entity.Id,
            SpaceId = entity.SpaceId,
            Name = entity.Name,
            Slug = entity.Slug,
            AccountType = entity.AccountType,
            Credentials = BuildCredentialsSummary(entity.AccountType, creds),
            EnvironmentIds = DeserializeEnvironmentIds(entity.EnvironmentIds)
        };
    }

    internal static object BuildCredentialsSummary(AccountType accountType, object creds)
    {
        return accountType switch
        {
            AccountType.Token => new TokenCredentialsSummary
            {
                TokenHasValue = creds is TokenCredentials tc && !string.IsNullOrEmpty(tc.Token)
            },
            AccountType.UsernamePassword => new UsernamePasswordCredentialsSummary
            {
                Username = (creds as UsernamePasswordCredentials)?.Username,
                PasswordHasValue = creds is UsernamePasswordCredentials up && !string.IsNullOrEmpty(up.Password)
            },
            AccountType.ClientCertificate => new ClientCertificateCredentialsSummary
            {
                CertificateDataHasValue = creds is ClientCertificateCredentials cert && !string.IsNullOrEmpty(cert.ClientCertificateData),
                CertificateKeyDataHasValue = creds is ClientCertificateCredentials certKey && !string.IsNullOrEmpty(certKey.ClientCertificateKeyData)
            },
            AccountType.AmazonWebServicesAccount => new AwsCredentialsSummary
            {
                AccessKey = (creds as AwsCredentials)?.AccessKey,
                SecretKeyHasValue = creds is AwsCredentials aws && !string.IsNullOrEmpty(aws.SecretKey)
            },
            AccountType.AmazonWebServicesRoleAccount => new AwsRoleCredentialsSummary
            {
                AccessKey = (creds as AwsRoleCredentials)?.AccessKey,
                SecretKeyHasValue = creds is AwsRoleCredentials role && !string.IsNullOrEmpty(role.SecretKey),
                RoleArn = (creds as AwsRoleCredentials)?.RoleArn,
                SessionDuration = (creds as AwsRoleCredentials)?.SessionDuration,
                ExternalIdHasValue = creds is AwsRoleCredentials roleExt && !string.IsNullOrEmpty(roleExt.ExternalId)
            },
            AccountType.AmazonWebServicesOidcAccount => new AwsOidcCredentialsSummary
            {
                RoleArn = (creds as AwsOidcCredentials)?.RoleArn,
                WebIdentityTokenHasValue = creds is AwsOidcCredentials awsOidc && !string.IsNullOrEmpty(awsOidc.WebIdentityToken)
            },
            AccountType.SshKeyPair => new SshKeyPairCredentialsSummary
            {
                Username = (creds as SshKeyPairCredentials)?.Username,
                PrivateKeyFileHasValue = creds is SshKeyPairCredentials ssh && !string.IsNullOrEmpty(ssh.PrivateKeyFile),
                PassphraseHasValue = creds is SshKeyPairCredentials sshP && !string.IsNullOrEmpty(sshP.PrivateKeyPassphrase)
            },
            AccountType.AzureServicePrincipal => new AzureServicePrincipalCredentialsSummary
            {
                SubscriptionNumber = (creds as AzureServicePrincipalCredentials)?.SubscriptionNumber,
                ClientId = (creds as AzureServicePrincipalCredentials)?.ClientId,
                TenantId = (creds as AzureServicePrincipalCredentials)?.TenantId,
                KeyHasValue = creds is AzureServicePrincipalCredentials az && !string.IsNullOrEmpty(az.Key)
            },
            AccountType.AzureOidc => new AzureOidcCredentialsSummary
            {
                SubscriptionNumber = (creds as AzureOidcCredentials)?.SubscriptionNumber,
                ClientId = (creds as AzureOidcCredentials)?.ClientId,
                TenantId = (creds as AzureOidcCredentials)?.TenantId,
                JwtHasValue = creds is AzureOidcCredentials oidc && !string.IsNullOrEmpty(oidc.Jwt)
            },
            AccountType.GoogleCloudAccount => new GcpCredentialsSummary
            {
                JsonKeyHasValue = creds is GcpCredentials gcp && !string.IsNullOrEmpty(gcp.JsonKey)
            },
            AccountType.OpenClawGateway => new OpenClawGatewayCredentialsSummary
            {
                GatewayTokenHasValue = creds is OpenClawGatewayCredentials oc && !string.IsNullOrEmpty(oc.GatewayToken),
                HooksTokenHasValue = creds is OpenClawGatewayCredentials ocH && !string.IsNullOrEmpty(ocH.HooksToken)
            },
            _ => null
        };
    }

    internal static string SerializeEnvironmentIds(List<int> environmentIds)
    {
        if (environmentIds == null || environmentIds.Count == 0) return null;

        return JsonSerializer.Serialize(environmentIds);
    }

    internal static List<int> DeserializeEnvironmentIds(string json)
    {
        if (string.IsNullOrEmpty(json)) return new();

        try { return JsonSerializer.Deserialize<List<int>>(json, SquidJsonDefaults.CaseInsensitive); }
        catch { return new(); }
    }
}
