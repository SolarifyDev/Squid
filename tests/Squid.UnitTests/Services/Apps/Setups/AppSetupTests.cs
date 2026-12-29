using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Moq;
using Npgsql;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Api.Errors;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Apps.Sources;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Git;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Apps;
using Squid.Core.Validators.Apps;
using Squid.Core.Validators.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Attributes;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums;
using Squid.Message.Enums.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Apps.Setups;

public class AppSetupTests
{
    // The task is stopped by then: whoever stopped it is not told that it failed, and the sweep finds the run.
    [Fact]
    public async Task ARunThatCannotBeWoken_IsNoFailureOfStoppingItsTask()
    {
        var store = new Mock<IAppSetupStore>();
        store.Setup(s => s.WakeByTaskAsync(42, It.IsAny<CancellationToken>())).ThrowsAsync(new NpgsqlException("gone"));

        await new AppSetupMaintenance(store.Object, Mock.Of<IAppSetupDataProvider>(), Mock.Of<IAppSetupQueue>(), Mock.Of<IAppSourceStore>(), null).ContinueAfterTaskAsync(42, CancellationToken.None);

        store.VerifyAll();
    }

    // Starting a run is the approval of one publish, so it must ask for all that the publish asks for, and offer the same. Only a run can also fetch what it publishes.
    [Fact]
    public void StartingARun_AsksForThePermissionsOfPublishing_AndTakesTheSameFields()
    {
        Permissions(typeof(StartAppSetupCommand)).ShouldBe(Permissions(typeof(PublishAppCommand)), ignoreOrder: true);
        Fields(typeof(PublishAppCommand)).Except(Fields(typeof(StartAppSetupCommand))).ShouldBe([$"{nameof(PublishAppCommand.SeenDeploymentId)} {typeof(int?)} "], "a run looks itself, at the moment it is started");
        Fields(typeof(StartAppSetupCommand)).Except(Fields(typeof(PublishAppCommand))).Select(f => f.Split(' ')[0]).ShouldBe([nameof(StartAppSetupCommand.SourceAddress), nameof(StartAppSetupCommand.AccessToken), nameof(StartAppSetupCommand.AccessTokenUser)], ignoreOrder: true);
    }

    // Every list and the live stream load the whole run: what it keeps for the app must not come along. Only whether there were some is told, which is a yes or no.
    [Theory]
    [InlineData(typeof(AppSetupRun))]
    [InlineData(typeof(AppSetupDto))]
    public void TheVariablesOfARun_AreNoPropertyOfIt(Type run) => run.GetProperties().Where(p => p.Name.Contains("Variable")).Select(p => (p.Name, p.PropertyType)).ShouldBe([("HadVariables", typeof(bool?))]);

    private static string[] Permissions(Type message) => message.GetCustomAttributes<RequiresPermissionAttribute>().Select(a => $"{a.Permission} unless {a.UnlessNamed}").ToArray();

    private static string[] Fields(Type message) => message.GetProperties().Select(p => $"{p.Name} {p.PropertyType} {p.GetCustomAttribute<ResourceScopeAttribute>()?.Kind}").ToArray();

    [Theory]
    [InlineData("Acme", "1.0", null, null)]
    [InlineData("", "1.0", null, null)]
    [InlineData("Acme", " ", null, null)]
    [InlineData("Acme", "1.0", "a\u200bb", null)]
    [InlineData("Acme", "1.0", null, 0)]
    [InlineData("Acme", "1.0", null, 65536)]
    [InlineData("Acme", "1.0", "long", 80)]
    public async Task WhatPublishingRefusesAtOnce_StartingARunRefusesWithTheSameWords(string packageId, string version, string name, int? port)
    {
        if (name == "long") name = new string('x', PublishAppCommandValidator.MaxNameLength + 1);

        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { PackageId = packageId, Version = version, Name = name, ContainerPort = port });
        var publish = await new PublishAppCommandValidator().ValidateAsync(new PublishAppCommand { PackageId = packageId, Version = version, Name = name, ContainerPort = port });

        start.Errors.Select(e => e.ErrorMessage).ShouldBe(publish.Errors.Select(e => e.ErrorMessage));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef0123", true)]
    [InlineData("", false)]
    [InlineData("abc", false)]
    [InlineData("z123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef0123", false)]
    public async Task OnlyAWholeSha256_CanBeAskedFor(string sha256, bool isValid)
    {
        var publish = await new PublishAppCommandValidator().ValidateAsync(new PublishAppCommand { PackageId = "Acme", Version = "1.0", PackageSha256 = sha256 });
        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { PackageId = "Acme", Version = "1.0", PackageSha256 = sha256 });

        (publish.IsValid, start.IsValid).ShouldBe((isValid, isValid));
    }

    // The server has no rights of its own that could be asked again later, not even when a call of it carries a key.
    [Theory]
    [InlineData(false, 5, true)]
    [InlineData(true, 5, false)]
    [InlineData(false, null, false)]
    [InlineData(false, 0, false)]
    public void OnlyAPersonIsKeptWithARun(bool isServer, int? userId, bool isKept)
    {
        var caller = Mock.Of<ICurrentUser>(u => u.IsInternal == isServer && u.Id == userId);
        var request = Mock.Of<IRequestProvenanceAccessor>(p => p.Current == new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 7, null));
        var reader = new ActingPersonReader(caller, request);

        if (isKept) reader.Current(2).ShouldBe(new ActingPerson(5, 2, 7, null));
        else Should.Throw<ActingPersonLostException>(() => reader.Current(2));
    }

    // What says that Squid is in trouble is tried again; an answer of publishing is final, and a person who lost their access is told so.
    [Theory]
    [InlineData("database", null)]
    [InlineData("save", null)]
    [InlineData("disk", null)]
    [InlineData("stopped", null)]
    [InlineData("refused", AppSetupResultCodes.Refused)]
    [InlineData("app gone", AppSetupResultCodes.Refused)]
    [InlineData("not confirmed", AppSetupResultCodes.PublicValuesNotConfirmed)]
    [InlineData("changed meanwhile", AppSetupResultCodes.Refused)]
    [InlineData("fault", AppSetupResultCodes.UnexpectedError)]
    [InlineData("scripts", AppSetupResultCodes.PackageScriptsNotRun)]
    [InlineData("steps", AppSetupResultCodes.StepsChangedByHand)]
    [InlineData("permission", AppSetupResultCodes.AccessLost)]
    [InlineData("person", AppSetupResultCodes.AccessLost)]
    public async Task APublishThatThrows_EndsTheRun_OrIsTriedAgain(string what, string code)
    {
        Exception thrown = what switch
        {
            "database" => new NpgsqlException("secret host name"),
            "save" => new DbUpdateException("secret table"),
            "disk" => new IOException("disk"),
            "stopped" => new OperationCanceledException(),
            "permission" => new PermissionDeniedException(Permission.ReleaseCreate, "no"),
            "person" => new ActingPersonLostException("the account is disabled"),
            "not confirmed" => new Squid.Core.Services.Publishing.Exceptions.PublicValuesNotConfirmedException([], Squid.Core.Services.Publishing.Exceptions.PublicValuesNotConfirmedException.OnlyAPerson),
            "app gone" => new DeploymentEntityNotFoundException("Project", 7),
            "changed meanwhile" => new LastProjectOwnerException(7),
            "scripts" => new PackageScriptsNotRunException(["PreDeploy.sh", "PostDeploy.ps1"]),
            "steps" => new StepsChangedByHandException(new Squid.Message.Models.Publishing.ChangedSteps { Names = ["Deploy package", "Build and run"] }),
            "fault" => new NullReferenceException("secret detail"),
            _ => new AppServerChangeException("Shop")
        };

        var detail = what switch
        {
            "fault" => "Squid ran into an unexpected error while it published this version. Its log says more.",
            "scripts" => "PreDeploy.sh, PostDeploy.ps1",
            "steps" => "Deploy package, Build and run",
            _ => thrown.Message
        };

        var (store, runner) = Runner(p => p.ThrowsAsync(thrown));

        await runner.AdvanceAsync(7, CancellationToken.None);

        store.Verify(s => s.FinishAsync(7, 3, It.Is<AppSetupOutcome>(o => o.Status == AppSetupStatus.Failed && o.Code == code && o.Detail == detail), It.IsAny<CancellationToken>()), Times.Exactly(code == null ? 0 : 1));
        store.Verify(s => s.ReleaseAsync(7, 3, true), Times.Exactly(code == null ? 1 : 0));
    }

    // The words of these are for the person, so the run ends with them. Trouble of Squid is tried again, as it is while publishing.
    [Theory]
    [InlineData("git", AppSetupResultCodes.SourceUnusable)]
    [InlineData("empty", AppSetupResultCodes.SourceUnusable)]
    [InlineData("permission", AppSetupResultCodes.AccessLost)]
    [InlineData("package", AppSetupResultCodes.Refused)]
    [InlineData("disk", null)]
    public async Task AFetchThatThrows_EndsTheRun_OrIsTriedAgain_AndPublishesNothing(string what, string code)
    {
        Exception thrown = what switch
        {
            "git" => new GitSourceException(GitSourceErrorKind.FolderNotFound),
            "empty" => new AppSetupSourceEmptyException([".env"]),
            "permission" => new PermissionDeniedException(Permission.FeedEdit, "no"),
            "package" => new AppAlreadyExistsException("shop", null),
            _ => new IOException("disk")
        };

        var fetcher = new Mock<IAppSetupFetcher>();
        fetcher.Setup(f => f.FetchAsync(It.IsAny<AppSetupRun>(), 3, It.IsAny<CancellationToken>())).ThrowsAsync(thrown);
        var (store, runner) = Runner(p => p.ThrowsAsync(new InvalidOperationException("published")), AppSetupStep.Fetch, fetcher.Object);

        await runner.AdvanceAsync(7, CancellationToken.None);

        store.Verify(s => s.FinishAsync(7, 3, It.Is<AppSetupOutcome>(o => o.Code == code && o.Detail == thrown.Message), It.IsAny<CancellationToken>()), Times.Exactly(code == null ? 0 : 1));
        store.Verify(s => s.ReleaseAsync(7, 3, true), Times.Exactly(code == null ? 1 : 0));
    }

    [Theory]
    [InlineData("https://github.com/acme/shop/tree/main/web", null, null, null, null)]
    [InlineData("https://github.com/acme/shop", null, null, "shop", null)]
    [InlineData("https://github.com/acme/shop", "1.0.0", null, null, "Give a version or the address of a repository, not both.")]
    [InlineData("https://github.com/acme/shop", null, 7, "shop", "A new version of an app always uses the app's own package.")]
    [InlineData("https://github.com/acme/shop", null, 7, null, null)]
    [InlineData("https://github.com/acme/shop/pull/7", null, null, null, "This is not the https address of a repository or of a folder in it.")]
    [InlineData("", null, null, null, "This is not the https address of a repository or of a folder in it.")]
    public async Task AnAddress_StandsInForThePackageAndTheVersion(string address, string version, int? projectId, string packageId, string expected)
    {
        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { SourceAddress = address, Version = version, ProjectId = projectId, PackageId = packageId });

        start.Errors.Select(e => e.ErrorMessage).ShouldBe(expected == null ? [] : [expected]);
    }

    [Fact]
    public async Task TheFileOfAVersion_IsNotGivenWithAnAddress()
    {
        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { SourceAddress = "https://github.com/acme/shop", PackageSha256 = new string('a', 64) });

        start.Errors.ShouldHaveSingleItem().PropertyName.ShouldBe(nameof(StartAppSetupCommand.PackageSha256));
    }

    // People paste addresses with a password in them: such a field is left out of the log and of a plan.
    [Fact]
    public void TheAddress_IsTreatedAsASecret_UntilItIsCleaned()
    {
        typeof(StartAppSetupCommand).GetProperty(nameof(StartAppSetupCommand.SourceAddress))!.GetCustomAttribute<SecretFieldAttribute>().ShouldNotBeNull();

        AppSetupSources.Read(AppSetupSources.Of("https://amy:hunter2@github.com/acme/shop/tree/main/web?token=x#y")).Address.ShouldBe("https://github.com/acme/shop/tree/main/web");
        AppSetupSources.Of(null).ShouldBeNull();
    }

    // The mark is what keeps a value out of the log, the audit, the API description and a plan.
    // Many proxies and MCP clients give up after 60 seconds, and a call that applies a plan does both.
    [Fact]
    public void AskingForTheCommitAndReadingTheRepository_FitIntoOneCall()
    {
        var setting = new AppSetupSetting();

        (setting.CheckSourceWithin + setting.ReadSourceWithin).ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(45));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("0123456", false)]
    [InlineData("main", false)]
    [InlineData("--upload-pack=x", false)]
    public async Task ThePublishedCommit_IsAFullId_OrLeftForThePreviewToName(string commit, bool isValid) => (await new PublishAppSourceCommandValidator().ValidateAsync(new PublishAppSourceCommand { ProjectId = 1, SeenCommit = commit })).IsValid.ShouldBe(isValid);

    [Fact]
    public void PublishingTheAppsRepository_AsksForWhatPublishingANewVersionAsksFor()
    {
        static IEnumerable<string> Permissions(Type command) => command.GetCustomAttributes<RequiresPermissionAttribute>().Where(p => p.UnlessNamed == null).Select(p => p.Permission.ToString());

        Permissions(typeof(PublishAppSourceCommand)).ShouldBe(Permissions(typeof(PublishAppCommand)), ignoreOrder: true);
        typeof(PublishAppSourceCommand).GetCustomAttribute<ChangeRiskAttribute>()!.Risk.ShouldBe(ChangeRisk.High);
    }

    [Theory]
    [InlineData(nameof(StartAppSetupCommand.AccessToken))]
    [InlineData(nameof(StartAppSetupCommand.AccessTokenUser))]
    public void TheAccessToken_IsMarkedAsASecret(string field) => typeof(StartAppSetupCommand).GetProperty(field)!.GetCustomAttribute<SecretFieldAttribute>().ShouldNotBeNull();

    // Whatever loads a run or an app may show it.
    [Theory]
    [InlineData(typeof(AppSetupRun))]
    [InlineData(typeof(AppSetupDto))]
    [InlineData(typeof(AppSetupSourceDto))]
    public void ARun_HasNoPropertyForItsAccessToken(Type run) => run.GetProperties().ShouldAllBe(p => !p.Name.Contains("Token"));

    [Fact]
    public void AnApp_SaysOnlyThatThereIsAToken() => typeof(AppSourceDto).GetProperties().Where(p => p.Name.Contains("Token")).Select(p => (p.Name, p.PropertyType))
        .ShouldBe([("HasAccessToken", typeof(bool)), ("AccessTokenDate", typeof(DateTimeOffset?)), ("AccessTokenRefusedDate", typeof(DateTimeOffset?))]);

    [Theory]
    [InlineData("ghp_abc", null, true)]
    [InlineData(" ghp_abc\n", null, true)]
    [InlineData("ghp_abc", "gitlab+deploy-token-1", true)]
    [InlineData("", null, false)]
    [InlineData("  ", null, false)]
    [InlineData("hunter2 hunter2", null, false)]
    [InlineData("hunter2\r\nX-Other: 1", null, false)]
    [InlineData("hünter2", null, false)]
    [InlineData("long", null, false)]
    [InlineData("hunter2", "amy:x", false)]
    [InlineData("hunter2", "", false)]
    [InlineData(null, "amy", false)]
    public async Task AnAccessToken_IsOneWord_AndNoRefusalRepeatsIt(string token, string user, bool isValid)
    {
        if (token == "long") token = new string('x', 4097);

        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { SourceAddress = "https://github.com/acme/shop", AccessToken = token, AccessTokenUser = user });

        start.IsValid.ShouldBe(isValid);
        start.Errors.ShouldAllBe(e => !e.ErrorMessage.Contains("hunter2") && !e.ErrorMessage.Contains("xxx") && !e.ErrorMessage.Contains("amy"));
    }

    [Fact]
    public async Task AnAccessToken_GoesOnlyWithAnAddress()
    {
        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { PackageId = "Acme", Version = "1.0", AccessToken = "abc" });

        start.Errors.ShouldHaveSingleItem().PropertyName.ShouldBe(nameof(StartAppSetupCommand.AccessToken));
    }

    // What a token is for: the page does not matter, the host, its port and the repository do.
    [Theory]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b.git", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b/-/tree/next/web", true)]
    [InlineData("https://gitlab.com/a/b", "https://GitLab.com./a/b/", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com:443/a/b", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com:8443/a/b", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/c", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/B", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b/c", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com.evil.test/a/b", false)]
    [InlineData("https://github.com/a/b", "https://github.com/a/b/tree/main/web", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com//a///b//", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/%61/b%2Egit", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b.GIT", true)]
    [InlineData("https://gitlab.com/a/my~shop", "https://gitlab.com/a/my%7Eshop", true)]
    [InlineData("https://gitlab.com/a/caf%C3%A9", "https://gitlab.com/a/caf%c3%a9", true)]
    [InlineData("https://gitlab.com/a/café", "https://gitlab.com/a/caf%C3%A9", true)]
    [InlineData("https://gitlab.com/a/b(1)", "https://gitlab.com/a/b%281%29", true)]
    [InlineData("https://bücher.example/a/b", "https://xn--bcher-kva.example/a/b", true)]
    [InlineData("https://gitlab.com/a/b", "https://amy:x@gitlab.com/a/b?x=1#y", true)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/%42", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b%20", false)]
    [InlineData("https://gitlab.com/a/b", "https://gitlab.com/a/b%2520", false)]
    public void AToken_IsForOneRepository(string one, string other, bool isSame) => (AppSourcePlace.Of(one).Repository == AppSourcePlace.Of(other).Repository).ShouldBe(isSame);

    // Such an address does not say which repository it means, or not to everybody the same. Http is refused with it, so a token never leaves unencrypted, whichever hosts are trusted.
    [Theory]
    [InlineData("http://git.internal/a/b")]
    [InlineData("HTTP://git.internal/a/b")]
    [InlineData("https://gitlab.com/a/../c/b")]
    [InlineData("https://gitlab.com/a/%2e%2E/c/b")]
    [InlineData("https://gitlab.com/a/./b")]
    [InlineData("https://gitlab.com/a/b/..")]
    [InlineData("https://gitlab.com/a%2Fb")]
    [InlineData("https://gitlab.com/a/b%2fc")]
    [InlineData("https://gitlab.com/a/b%5Cc")]
    [InlineData("https://github.com/a/b%2Fc/tree/main")]
    public async Task AnAddressThatIsNotPlain_IsRefused_BeforeAnythingIsSent(string address)
    {
        AppSourcePlace.Of(address).ShouldBeNull();

        var start = await new StartAppSetupCommandValidator().ValidateAsync(new StartAppSetupCommand { SourceAddress = address, AccessToken = "abc", AccessTokenUser = "amy" });

        start.Errors.ShouldHaveSingleItem().ErrorMessage.ShouldBe("This is not the https address of a repository or of a folder in it.");
    }

    [Theory]
    [InlineData("https://github.com/a/b", "oauth2")]
    [InlineData("https://gitlab.example.com/a/b", "oauth2")]
    [InlineData("https://gitee.com/a/b", "oauth2")]
    [InlineData("https://bitbucket.org/a/b", "x-token-auth")]
    public void AToken_GoesWithTheNameItsHostTakes(string repository, string expected) => GitTokenUsers.For(repository).ShouldBe(expected);

    [Theory]
    [InlineData("https://github.com/acme/shop", "shop")]
    [InlineData("https://github.com/acme/Shop.js.git", "Shop.js")]
    [InlineData("https://github.com/acme/.github/tree/main/web", "github")]
    [InlineData("https://gitlab.com/a/b/my%20shop", "my-shop")]
    [InlineData("https://gitlab.com/a/b/a--b_-_c~", "a-b-c")]
    [InlineData("https://gitlab.com/a/b/%E5%95%86%E5%BA%97", null)]
    public void ANewApp_IsNamedAfterItsRepository(string address, string expected)
    {
        if (expected == null)
        {
            Should.Throw<RecipeInputInvalidException>(() => AppSetupSources.NameOf(address));
            return;
        }

        AppSetupSources.NameOf(address).ShouldBe(expected);
        BuiltInPackageIds.Resolve(expected, null).ShouldBe(expected);
    }

    [Fact]
    public void ARunKeepsOnlyTheFirstNamesOfWhatWasLeftOut_AndHowManyThereAre()
    {
        var names = Enumerable.Range(0, 200).Select(i => $"{i}.pem").ToList();
        var snapshot = new GitSnapshot(new GitRevision("https://github.com/acme/shop", "main", "abc"), 1, 1, true, true, names, names);

        var kept = AppSetupSources.Read(AppSetupSources.Of(new AppSetupSourceDto { Address = "https://github.com/acme/shop" }, new GitLocation(null, "web"), snapshot));

        (kept.LeftOut.Count, kept.LeftOutCount, kept.LinksLeftOut.Count, kept.LinksLeftOutCount).ShouldBe((AppSetupSources.MaxNames, 200, AppSetupSources.MaxNames, 200));
        (kept.Address, kept.Reference, kept.Folder, kept.Commit, kept.HasSubmodules, kept.UsesLfs).ShouldBe(("https://github.com/acme/shop", "main", "web", "abc", true, true));
    }

    [Fact]
    public async Task AServerThatIsShuttingDown_LetsGoOfTheRun_WithoutCountingItAsAFailure()
    {
        using var stopping = new CancellationTokenSource();
        var (store, runner) = Runner(p => p.Returns<AppSetupState, int, CancellationToken>(async (_, _, ct) =>
        {
            await stopping.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return null;
        }));

        await runner.AdvanceAsync(7, stopping.Token);

        store.Verify(s => s.ReleaseAsync(7, 3, false), Times.Once);
    }

    // Between counting the publish and reading what goes with it another server can take the run. An empty answer must not look like "no variables".
    [Fact]
    public async Task ARunLostBeforeItsVariablesAreRead_IsNotPublishedWithoutThem()
    {
        var store = new Mock<IAppSetupStore>();
        var people = new Mock<IActingPersonRunner>(MockBehavior.Strict);
        store.Setup(s => s.BeginPublishAsync(7, 3, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        store.Setup(s => s.ReadVariablesAsync(7, 3, It.IsAny<CancellationToken>())).ReturnsAsync((false, null));
        var publisher = new AppSetupPublisher(store.Object, Mock.Of<IAppSetupDataProvider>(), Mock.Of<IPublishedProjectDataProvider>(), people.Object, Mock.Of<IAppSetupVariables>(), Mock.Of<IAppSetupRepairer>(), Mock.Of<IAppSourceService>(), Mock.Of<IAppDeploymentStarter>(), new AppSetupSetting());

        (await publisher.PublishAsync(new AppSetupState(new AppSetupRun { Id = 7, SpaceId = 1, PackageId = "Acme", CreatedDate = DateTimeOffset.UtcNow }, null), 3, CancellationToken.None)).ShouldBeNull();

        people.VerifyNoOtherCalls();
    }

    // The parser quotes the text it stumbles over.
    [Fact]
    public void VariablesThatCannotBeRead_AreNotQuotedInTheError()
    {
        var protector = Mock.Of<IAtRestSecretProtector>(p => p.Unprotect(It.IsAny<string>(), It.IsAny<EncryptionContext>()) == "hunter2");

        Should.Throw<AppSetupVariablesUnreadableException>(() => new AppSetupVariables(protector).Read("stored", 1)).ToString().ShouldNotContain("JsonException");
    }

    private static (Mock<IAppSetupStore>, AppSetupRunner) Runner(Action<Moq.Language.Flow.ISetup<IAppSetupPublisher, Task<AppSetupOutcome>>> publish, AppSetupStep step = AppSetupStep.Prepare, IAppSetupFetcher fetcher = null)
    {
        var store = new Mock<IAppSetupStore>();
        var data = new Mock<IAppSetupDataProvider>();
        var publisher = new Mock<IAppSetupPublisher>();

        store.Setup(s => s.ClaimAsync(7, It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(3);
        store.Setup(s => s.RenewAsync(7, 3, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        data.Setup(d => d.FindAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new AppSetupState(new AppSetupRun { Id = 7, Step = step }, null));
        publish(publisher.Setup(p => p.PublishAsync(It.IsAny<AppSetupState>(), 3, It.IsAny<CancellationToken>())));

        return (store, new AppSetupRunner(store.Object, data.Object, fetcher ?? Mock.Of<IAppSetupFetcher>(), publisher.Object, Mock.Of<IAppSetupVerifier>(), new SquidRefusalReader(), new AppSetupSetting()));
    }
}
