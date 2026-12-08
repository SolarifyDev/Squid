using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Events;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>
/// Real Postgres, real DI, real encryption: an account edit that does not re-send its secrets keeps them (still encrypted
/// at rest), and the DocumentModified event the edit produces names the changed fields, is attributed to the editing user,
/// and never carries a secret — neither in the event row nor in the snapshot side table.
/// </summary>
[Collection("EventsAudit")]
public class IntegrationAccountEditKeepsSecrets : IntegrationTestBase<IntegrationAccountEditKeepsSecrets>
{
    private const int SpaceId = 870;
    private const string StoredSecret = "stored-password-7f3a-SECRET";
    private const string RotatedSecret = "rotated-password-91bc-SECRET";

    public IntegrationAccountEditKeepsSecrets() : base("AccountEditKeepsSecrets", "squid_it_account_edit")
    {
    }

    private sealed class Editor : ICurrentUser
    {
        public int? Id => 4242;
        public string Name => "alice";
        public bool IsInternal => false;
    }

    // The base registers its DbContext with the internal user; an edit from a person runs on a context that knows them.
    private Action<ContainerBuilder> AsEditor()
    {
        var connectionString = CurrentScope.Resolve<SquidDbContext>().Database.GetConnectionString();

        return builder => builder.Register(c => new SquidDbContext(new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().Options, new Editor(), c.Resolve<IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
    }

    private async Task<int> CreateAccountAsync()
    {
        var created = await Run<IDeploymentAccountService, CreateDeploymentAccountResponseData>(service => service.CreateAsync(new CreateDeploymentAccountCommand
        {
            SpaceId = SpaceId, Name = "Cluster login", AccountType = AccountType.UsernamePassword,
            Credentials = JsonDocument.Parse($$"""{"username":"admin","password":"{{StoredSecret}}"}""").RootElement
        }, CancellationToken.None)).ConfigureAwait(false);

        return created.DeploymentAccount.Id;
    }

    private Task<UpdateDeploymentAccountResponseData> EditAsync(UpdateDeploymentAccountCommand command) => Run<IDeploymentAccountService, UpdateDeploymentAccountResponseData>(service => service.UpdateAsync(command, CancellationToken.None), AsEditor());

    private async Task<UsernamePasswordCredentials> StoredCredentialsAsync(int id) => await Run<IDeploymentAccountDataProvider, UsernamePasswordCredentials>(async provider =>
        (UsernamePasswordCredentials)DeploymentAccountCredentialsConverter.Deserialize(AccountType.UsernamePassword, (await provider.GetAccountByIdAsync(id).ConfigureAwait(false)).Credentials)).ConfigureAwait(false);

    private Task<string> RawCredentialsColumnAsync(int id) => Run<IRepository, string>(async repository => (await repository.QueryNoTracking<DeploymentAccount>(a => a.Id == id).SingleAsync().ConfigureAwait(false)).Credentials);

    private Task<List<Event>> ModifiedEventsAsync() => Run<IRepository, List<Event>>(repository => repository.QueryNoTracking<Event>(e => e.SpaceId == SpaceId && e.Category == EventCategory.DocumentModified).OrderBy(e => e.Id).ToListAsync());

    private Task<List<EventDocumentSnapshot>> SnapshotsAsync() => Run<IRepository, List<EventDocumentSnapshot>>(repository => repository.QueryNoTracking<EventDocumentSnapshot>().ToListAsync());

    private static List<DocumentFieldChange> ChangesOf(Event @event) => JsonSerializer.Deserialize<DocumentEventReferences>(@event.ReferencesJson).Changes.ToList();

    [Fact]
    public async Task RenameWithoutResendingThePassword_KeepsItEncrypted_AndRecordsOnlyTheRename()
    {
        var id = await CreateAccountAsync();

        await EditAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Name = "Cluster login (prod)", AccountType = AccountType.UsernamePassword, Credentials = JsonDocument.Parse("""{"username":"admin","password":""}""").RootElement });

        (await StoredCredentialsAsync(id)).Password.ShouldBe(StoredSecret, "a secret the edit did not re-send must survive");

        var raw = await RawCredentialsColumnAsync(id);
        raw.ShouldStartWith("SQUID_ENCRYPTED_V2:");
        raw.ShouldNotContain(StoredSecret);

        var modified = (await ModifiedEventsAsync()).ShouldHaveSingleItem();
        modified.Username.ShouldBe("alice");
        modified.UserId.ShouldBe(4242);

        var change = ChangesOf(modified).ShouldHaveSingleItem();
        change.Field.ShouldBe("Name");
        change.OldValue.ShouldBe("Cluster login");
        change.NewValue.ShouldBe("Cluster login (prod)");
    }

    [Fact]
    public async Task RotatingThePassword_RecordsThatItChanged_WithoutEitherValue_Anywhere()
    {
        var id = await CreateAccountAsync();

        await EditAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Credentials = JsonDocument.Parse($$"""{"password":"{{RotatedSecret}}"}""").RootElement });

        (await StoredCredentialsAsync(id)).Password.ShouldBe(RotatedSecret);
        (await RawCredentialsColumnAsync(id)).ShouldNotContain(RotatedSecret);

        var modified = (await ModifiedEventsAsync()).ShouldHaveSingleItem();
        var change = ChangesOf(modified).ShouldHaveSingleItem();
        change.Field.ShouldBe("Credentials.Password");
        change.IsSecret.ShouldBeTrue();

        modified.ReferencesJson.ShouldNotContain(StoredSecret);
        modified.ReferencesJson.ShouldNotContain(RotatedSecret);

        foreach (var snapshot in await SnapshotsAsync())
        {
            (snapshot.BeforeJson ?? "").ShouldNotContain(StoredSecret);
            (snapshot.AfterJson ?? "").ShouldNotContain(RotatedSecret);
        }
    }

    [Fact]
    public async Task ClearingAnOptionalSecret_TakesAnExplicitRequest_AndIsRecorded()
    {
        var created = await Run<IDeploymentAccountService, CreateDeploymentAccountResponseData>(service => service.CreateAsync(new CreateDeploymentAccountCommand
        {
            SpaceId = SpaceId, Name = "Deploy key", AccountType = AccountType.SshKeyPair,
            Credentials = JsonDocument.Parse("""{"username":"deploy","privateKeyFile":"KEY","privateKeyPassphrase":"pass-phrase-SECRET"}""").RootElement
        }, CancellationToken.None));

        await EditAsync(new UpdateDeploymentAccountCommand { Id = created.DeploymentAccount.Id, SpaceId = SpaceId, ClearCredentialFields = new List<string> { "privateKeyPassphrase" } });

        var stored = await Run<IDeploymentAccountDataProvider, SshKeyPairCredentials>(async provider => (SshKeyPairCredentials)DeploymentAccountCredentialsConverter.Deserialize(AccountType.SshKeyPair, (await provider.GetAccountByIdAsync(created.DeploymentAccount.Id)).Credentials));

        stored.PrivateKeyPassphrase.ShouldBeNull();
        stored.PrivateKeyFile.ShouldBe("KEY");

        ChangesOf((await ModifiedEventsAsync()).ShouldHaveSingleItem()).ShouldHaveSingleItem().Field.ShouldBe("Credentials.PrivateKeyPassphrase");
    }

    [Fact]
    public async Task EditingThroughTheMediator_ReachesTheSameMergeAndAudit()
    {
        var id = await CreateAccountAsync();

        await Run<IMediator>(mediator => mediator.SendAsync<UpdateDeploymentAccountCommand, UpdateDeploymentAccountResponse>(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Name = "Via API" }));

        (await StoredCredentialsAsync(id)).Password.ShouldBe(StoredSecret);
        ChangesOf((await ModifiedEventsAsync()).ShouldHaveSingleItem()).ShouldHaveSingleItem().Field.ShouldBe("Name");
    }

    [Fact]
    public async Task CertificateEdit_RecordsTheChangedFields()
    {
        var created = await Run<ICertificateService, Squid.Message.Events.Deployments.Certificate.CertificateCreatedEvent>(service => service.CreateCertificateAsync(new CreateCertificateCommand { SpaceId = SpaceId, Name = "Ingress", ValidityDays = 30 }, CancellationToken.None));

        await Run<ICertificateService>(service => service.UpdateCertificateAsync(new UpdateCertificateCommand { SpaceId = SpaceId, Id = created.Data.Id, Name = "Ingress (renewed)" }, CancellationToken.None), AsEditor());

        var modified = (await ModifiedEventsAsync()).ShouldHaveSingleItem();
        modified.Username.ShouldBe("alice");
        ChangesOf(modified).ShouldContain(c => c.Field == "Name" && c.OldValue == "Ingress" && c.NewValue == "Ingress (renewed)");
    }
}
