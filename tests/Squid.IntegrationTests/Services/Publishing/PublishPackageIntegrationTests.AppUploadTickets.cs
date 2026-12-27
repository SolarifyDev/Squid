using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Server;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.BuiltInPackages;
using System.Security.Cryptography;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>One-time upload URLs for an app's own package: what was asked when the ticket was issued is asked again when the file arrives.</summary>
public partial class PublishPackageIntegrationTests
{
    [Fact]
    public async Task ATicketForAnApp_StoresOneVersion_ThatItsUploaderMayTakeBack()
    {
        var world = await SetUpAppAsync();
        var file = StaticSite("by ticket");
        var ticket = await PrepareAsync(world, file, "2.0.0");

        (await SendFileAsync(world, ticket, file)).Data.Package.Version.ShouldBe("2.0.0");
        await Should.ThrowAsync<PackageUploadTicketUsedException>(() => SendFileAsync(world, ticket, file));

        (await RowAsync(world, "2.0.0")).ShouldSatisfyAllConditions(r => r.Source.ShouldBe("app"), r => r.PublishedBy.ShouldBe(world.Editor), r => r.PackageId.ShouldBe(PackageId));
        (await TakeBackAsync(world, "2.0.0")).Deleted.ShouldBeTrue();
    }

    [Fact]
    public async Task ATicketForAnApp_IsNotIssued_WhereTheVersionCouldNotBeUploaded()
    {
        var world = await SetUpAppAsync();
        var file = StaticSite("by ticket");
        var viewer = await AddPersonAsync(world.SpaceId, world.ProjectId, Squid.Core.Services.DataSeeding.BuiltInRoles.ProjectViewer);

        await Should.ThrowAsync<PermissionDeniedException>(() => PrepareAsync(world with { Editor = viewer }, file, "2.0.0"));

        await AddOtherProjectAsync(world, new Elsewhere());

        (await Should.ThrowAsync<AppUploadRefusedException>(() => PrepareAsync(world, file, "2.0.0"))).Message.ShouldBe(UsedElsewhereSentence);
    }

    [Fact]
    public async Task WhatChangedSinceTheTicketWasIssued_Counts_AndItsStatusSaysSo()
    {
        var world = await SetUpAppAsync();
        var file = StaticSite("by ticket");
        var ticket = await PrepareAsync(world, file, "2.0.0");

        await AddOtherProjectAsync(world, new Elsewhere());
        await Should.ThrowAsync<AppUploadRefusedException>(() => SendFileAsync(world, ticket, file));

        var status = await Run<IPackageUploadStatusService, Squid.Message.Models.BuiltInPackages.PackageUploadTicketStatusDto>(s => s.GetAsync(ticket.TicketId, world.Editor, CancellationToken.None));
        (status.State, status.Error).ShouldBe((PackageUploadTicketState.Failed, UsedElsewhereSentence));
        (await RowAsync(world, "2.0.0")).ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SomebodyWhoLostTheirRoleSinceTheTicketWasIssued_CannotUseIt(bool maySeeItStill)
    {
        var world = await SetUpAppAsync();
        var file = StaticSite("by ticket");
        var ticket = await PrepareAsync(world, file, "2.0.0");

        var viewer = await QueryAsync(r => r.QueryNoTracking<UserRole>(role => role.Name == Squid.Core.Services.DataSeeding.BuiltInRoles.ProjectViewer.Name).Select(role => role.Id).SingleAsync());

        if (maySeeItStill) await Run<IRepository>(r => r.ExecuteUpdateAsync<ScopedUserRole>(role => role.UserId == world.Editor, s => s.SetProperty(role => role.UserRoleId, viewer), CancellationToken.None));
        else await Run<IRepository>(r => r.ExecuteDeleteAsync<ScopedUserRole>(role => role.UserId == world.Editor));

        await Should.ThrowAsync<PermissionDeniedException>(() => SendFileAsync(world, ticket, file));
        (await RowAsync(world, "2.0.0")).ShouldBeNull();
    }

    [Fact]
    public async Task AVersionStoredMeanwhile_IsNotOverwrittenByATicket()
    {
        var world = await SetUpAppAsync();
        var file = StaticSite("by ticket");
        var ticket = await PrepareAsync(world, file, "2.0.0");
        await UploadAsync(world, "2.0.0", "somebody was faster");
        var stored = await RowAsync(world, "2.0.0");

        await Should.ThrowAsync<PackageVersionAlreadyExistsException>(() => SendFileAsync(world, ticket, file));

        (await RowAsync(world, "2.0.0")).Sha256.ShouldBe(stored.Sha256);
    }

    // Tickets are signed with the server's sign-in key and carry its address.
    private static void RegisterTicketKey(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-app-upload-ticket-key", ["ServerUrl:ExternalUrl"] = "https://squid.test" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(new ServerUrlSetting(configuration)).AsSelf();
    }

    private async Task<Squid.Message.Commands.BuiltInPackages.PackageUploadTicketDto> PrepareAsync(AppWorld world, byte[] file, string version)
    {
        var command = new CreateAppUploadTicketCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, Version = version, SizeBytes = file.Length, Sha256 = Convert.ToHexString(SHA256.HashData(file)) };

        return (await SendAsAsync<CreateAppUploadTicketCommand, CreateAppUploadTicketResponse>(world.Editor, command)).Data;
    }

    private Task<UploadAppVersionWithTicketResponse> SendFileAsync(AppWorld world, Squid.Message.Commands.BuiltInPackages.PackageUploadTicketDto ticket, byte[] file)
    {
        var command = new UploadAppVersionWithTicketCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, Ticket = ticket.UploadUrl[(ticket.UploadUrl.LastIndexOf('/') + 1)..], DeclaredSizeBytes = file.Length, Content = new MemoryStream(file) };

        return SendAsAsync<UploadAppVersionWithTicketCommand, UploadAppVersionWithTicketResponse>(world.Editor, command);
    }
}
