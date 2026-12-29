using System.IO.Compression;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.AiAgents;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Assistant;
using Squid.Message.Enums.Publishing;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.PackageStorage;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;
using SettingsRow = Squid.Core.Persistence.Entities.Assistant.AssistantModelSettings;
using SpaceEntity = Squid.Core.Persistence.Entities.Deployments.Space;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>
/// Questions to a model about a stored package, on a real database with a real package file and real permissions: who may ask, what goes out, and that a question is asked once whatever happens to the servers. Only the model
/// itself is played.
/// </summary>
public partial class PackageAdviceIntegrationTests : IntegrationTestBase<PackageAdviceIntegrationTests>, IDisposable
{
    private const string PackageId = "Acme.Shop";
    private const string Version = "1.0.0";
    private const string Provider = "model.example";
    private const string Key = "sk-blue-horse-battery-0123456789";

    private static readonly Permission[] WhatAPublisherHolds = [Permission.FeedView, Permission.MachineView, Permission.ProjectCreate, Permission.ProcessEdit, Permission.ReleaseCreate, Permission.ReleaseEdit, Permission.DeploymentCreate];

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-advice-{Guid.NewGuid():N}");
    private int _spaceId;
    private int _ownerId;

    public PackageAdviceIntegrationTests() : base("PackageAdvice", "squid_it_package_advice", Register)
    {
        Model.Reset();
        Jobs.EnqueuedJobs.Clear();
        Setting.Lease = new PackageAdviceSetting().Lease;
        Setting.MaxPerPersonAndHour = 5;
        Setting.MaxOpen = new PackageAdviceSetting().MaxOpen;
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private PlayedModel Model => CurrentScope.Resolve<PlayedModel>();

    private PackageAdviceSetting Setting => CurrentScope.Resolve<PackageAdviceSetting>();

    private MockSquidBackgroundJobClient Jobs => CurrentScope.Resolve<MockSquidBackgroundJobClient>();

    private static void Register(ContainerBuilder builder)
    {
        builder.RegisterType<PlayedModel>().AsSelf().As<IModelClient>().SingleInstance();
        builder.RegisterType<MockSquidBackgroundJobClient>().AsSelf().As<ISquidBackgroundJobClient>().SingleInstance();
        builder.RegisterInstance(new PackageAdviceSetting { RenewEvery = TimeSpan.FromMilliseconds(100), StoreAgainAfter = TimeSpan.FromMilliseconds(50) });
    }

    // === one question ===

    [Fact]
    public async Task APersonAsks_AndReadsWhatThePackageShows()
    {
        await SetUpAsync();

        var asked = await AskAsync();

        asked.Status.ShouldBe(PackageAdviceStatus.Waiting);
        Model.Requests.Count.ShouldBe(0, "the click only keeps the question");

        await RunQueuedAsync();

        var advice = await GetAsync();

        advice.Status.ShouldBe(PackageAdviceStatus.Done);
        advice.Proposals.ShouldHaveSingleItem().ShouldBe(new PackageProposal { Id = $"{advice.Id}-1", Kind = "port", Value = "3000", Reason = "It listens there.", File = "src/server.js", Line = 1, Quote = "|| 3000" });

        var row = await RowAsync();

        (row.InputTokens, row.OutputTokens).ShouldBe((30, 15));
        row.FilesRead.ShouldContain("src/server.js");
        row.FinishedDate.ShouldNotBeNull();
        row.LeaseOwner.ShouldBeNull();
    }

    [Fact]
    public async Task BeforeAnybodyAsks_ItSaysWhereTheFilesWouldGo_AndNothingIsSent()
    {
        await SetUpAsync();

        var advice = await GetAsync();

        advice.ShouldSatisfyAllConditions(a => a.Available.ShouldBeTrue(), a => a.Provider.ShouldBe(Provider), a => a.Model.ShouldBe("m1"), a => a.Id.ShouldBeNull(), a => a.Status.ShouldBeNull(), a => a.Proposals.ShouldBeEmpty());
        Jobs.EnqueuedJobs.ShouldBeEmpty();
        (await CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task NoSecretOfTheProject_IsInAnythingThatIsSentOrKept()
    {
        await SetUpAsync();
        await AskAsync();
        await RunQueuedAsync();

        var sent = string.Join("\n", Model.Requests.SelectMany(r => r.Messages).Select(m => m.Text));
        var row = await RowAsync();

        sent.ShouldContain("DB_PASSWORD");

        foreach (var secret in new[] { "correct-horse-staple", "only-in-the-env-file" })
        {
            sent.ShouldNotContain(secret);
            $"{row.Proposals}{row.FilesRead}".ShouldNotContain(secret);
        }
    }

    // === asked once ===

    [Fact]
    public async Task ClicksTogether_MakeOneQuestion()
    {
        await SetUpAsync();

        var other = await AddPersonAsync(WhatAPublisherHolds);
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => AskAsync(i % 2 == 0 ? _ownerId : other)));

        answers.Select(a => a.Id).Distinct().Count().ShouldBe(1);
        (await CountAsync()).ShouldBe(1);
        Jobs.EnqueuedJobs.Count.ShouldBe(1);
    }

    [Fact]
    public async Task TwoServersThatTakeTheSameQuestion_AskTheModelOnce()
    {
        await SetUpAsync();

        var id = (await AskAsync()).Id.Value;

        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AnswerAsync(id)));

        Model.Requests.Count.ShouldBe(3);
        (await RowAsync()).Claim.ShouldBe(1);
    }

    [Fact]
    public async Task AnAnsweredQuestion_IsNotAskedAgain_UntilTheFileOrTheModelIsAnother()
    {
        await SetUpAsync();

        var first = await AskAsync();

        await RunQueuedAsync();

        (await AskAsync()).Id.ShouldBe(first.Id);

        await SetModelAsync(model: "m2");

        var second = await AskAsync(change: c => c.Model = "m2");

        second.Id.ShouldNotBe(first.Id);

        await RunQueuedAsync();
        await PushAsync(("src/server.js", "listen(4000)"));

        (await GetAsync()).Id.ShouldBeNull("the answers were about another file");
        (await AskAsync(change: c => c.Model = "m2")).Id.ShouldNotBe(second.Id);
    }

    [Fact]
    public async Task AFailedQuestion_MayBeAskedAgain()
    {
        await SetUpAsync();
        Model.Play = (_, _) => throw new Squid.Core.Services.Assistant.Models.Exceptions.ModelUnauthorizedException(401);

        var first = await AskAsync();

        await RunQueuedAsync();

        (await GetAsync()).ShouldSatisfyAllConditions(a => a.Status.ShouldBe(PackageAdviceStatus.Failed), a => a.ResultCode.ShouldBe(PackageAdviceResultCodes.ModelRefused));
        (await AskAsync()).Id.ShouldNotBe(first.Id);
    }

    // === what may be asked ===

    [Theory]
    [InlineData("other.example", "m1")]
    [InlineData(Provider, "m2")]
    public async Task AModelThePersonWasNotShown_IsRefused_AndNothingIsKept(string provider, string model)
    {
        await SetUpAsync();

        await Should.ThrowAsync<PackageAdviceProviderChangedException>(() => AskAsync(change: c => (c.Provider, c.Model) = (provider, model)));

        (await CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task AnotherFileThanTheOneThePageShowed_IsRefused()
    {
        await SetUpAsync();

        await Should.ThrowAsync<PackageContentChangedException>(() => AskAsync(change: c => c.PackageSha256 = new string('a', 64)));
    }

    public static TheoryData<Permission> EveryPermission => new(WhatAPublisherHolds);

    [Theory]
    [MemberData(nameof(EveryPermission))]
    public async Task WhoeverMayNotPublish_MayNotAsk(Permission missing)
    {
        await SetUpAsync();

        var person = await AddPersonAsync(WhatAPublisherHolds.Except([missing]));

        await Should.ThrowAsync<PermissionDeniedException>(() => AskAsync(person));
        await Should.ThrowAsync<PermissionDeniedException>(() => CancelAsync(person));

        (await CountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task WhoeverMaySeeThePackage_ReadsTheAnswer_AndNobodyElse()
    {
        await SetUpAsync();
        await AskAsync();
        await RunQueuedAsync();

        (await GetAsync(await AddPersonAsync([Permission.FeedView]))).Proposals.Count.ShouldBe(1);

        await Should.ThrowAsync<PermissionDeniedException>(async () => await GetAsync(await AddPersonAsync([Permission.MachineView])));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutAModel_OrInASpaceClosedToAgents_NobodyCanAsk(bool closeTheSpace)
    {
        await SetUpAsync();

        if (closeTheSpace) await CloseTheSpaceAsync();
        else await SetModelAsync(enabled: false);

        (await GetAsync()).ShouldSatisfyAllConditions(a => a.Available.ShouldBeFalse(), a => a.Provider.ShouldBeNull());

        await Should.ThrowAsync<PackageAdviceNotAvailableException>(() => AskAsync());
    }

    [Fact]
    public async Task APersonAsksNoMoreThanTheLimit_FailedQuestionsIncluded()
    {
        await SetUpAsync();
        Setting.MaxPerPersonAndHour = 2;

        for (var i = 0; i < 2; i++)
        {
            await AskAsync();
            await CancelAsync(_ownerId);
        }

        await Should.ThrowAsync<PackageAdviceLimitReachedException>(() => AskAsync());

        (await AskAsync(await AddPersonAsync(WhatAPublisherHolds))).Status.ShouldBe(PackageAdviceStatus.Waiting);

        await SqlAsync($"UPDATE package_advice SET status = 'Failed', created_date = now() - interval '61 minutes'");
        await SqlAsync($"UPDATE package_advice SET status = 'Waiting', package_sha256 = 'another file' WHERE id = (SELECT min(id) FROM package_advice)");
        Setting.MaxPerPersonAndHour = 1;

        (await AskAsync()).Status.ShouldBe(PackageAdviceStatus.Waiting, "neither a failed nor an open one of more than an hour ago counts");
    }

    [Fact]
    public async Task ASpaceHasNoMoreOpenQuestionsThanTheLimit_AlsoWhenTheyComeTogether()
    {
        await SetUpAsync();

        foreach (var name in new[] { "A", "B", "C", "D" }) await PushAsync([("server.js", name)], name);

        var results = await Task.WhenAll(new[] { "A", "B", "C", "D" }.Select(async name => await Record.ExceptionAsync(() => AskAsync(packageId: name))));

        results.Count(r => r is PackageAdviceLimitReachedException).ShouldBe(2);
        results.Count(r => r == null).ShouldBe(2);
    }

    [Fact]
    public async Task AllSpacesTogether_HaveNoMoreOpenQuestionsThanTheLimit_AlsoWhenTheyComeTogether()
    {
        await SetUpAsync();
        Setting.MaxOpen = 3;

        var spaces = new List<(int Space, int Person)> { (_spaceId, _ownerId) };

        for (var i = 0; i < 5; i++) spaces.Add(await AddSpaceAsync());

        var results = await Task.WhenAll(spaces.Select(async s => await Record.ExceptionAsync(() => AskAsync(s.Person, spaceId: s.Space))));

        results.Count(r => r == null).ShouldBe(3);
        results.OfType<PackageAdviceLimitReachedException>().Count().ShouldBe(3);
        results.OfType<PackageAdviceLimitReachedException>().ShouldAllBe(r => r.Message == "Squid is already looking at 3 packages. Try again soon.");

        await SqlAsync($"UPDATE package_advice SET status = 'Failed'");

        (await AskAsync()).Status.ShouldBe(PackageAdviceStatus.Waiting, "one that is over takes no place");
    }

    // === between the click and the call ===

    public static TheoryData<string, string> WhatCanChange => new()
    {
        { "another model", PackageAdviceResultCodes.ProviderChanged },
        { "another provider", PackageAdviceResultCodes.ProviderChanged },
        { "switched off", PackageAdviceResultCodes.NotAvailable },
        { "space closed", PackageAdviceResultCodes.NotAvailable },
        { "person disabled", PackageAdviceResultCodes.NotAvailable },
        { "signed out", PackageAdviceResultCodes.NotAvailable },
        { "right taken away", PackageAdviceResultCodes.NotAvailable },
        { "another file", PackageAdviceResultCodes.PackageChanged }
    };

    [Theory]
    [MemberData(nameof(WhatCanChange))]
    public async Task WhatChangedBeforeTheModelIsAsked_StopsIt_AndNothingIsSent(string what, string code)
    {
        await SetUpAsync();
        await AskAsync();
        await ChangeAsync(what);
        await RunQueuedAsync();

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Failed), r => r.ResultCode.ShouldBe(code));
        Model.Requests.Count.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(WhatCanChange))]
    public async Task WhatChangesBetweenTwoCalls_StopsItBeforeTheNext(string what, string code)
    {
        await SetUpAsync();
        await AskAsync();
        Model.After(1, () => ChangeAsync(what));
        await RunQueuedAsync();

        (await RowAsync()).ResultCode.ShouldBe(code);
        Model.Requests.Count.ShouldBe(1);
        (await RowAsync()).InputTokens.ShouldBe(10, "what was spent is known all the same");
    }

    private Task ChangeAsync(string what) => what switch
    {
        "another model" => SetModelAsync(model: "m2"),
        "another provider" => SetModelAsync(endpoint: "https://other.example/v1"),
        "switched off" => SetModelAsync(enabled: false),
        "space closed" => CloseTheSpaceAsync(),
        "person disabled" => SqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {_ownerId}"),
        "signed out" => SqlAsync($"UPDATE user_account SET sign_in_version = sign_in_version + 1 WHERE id = {_ownerId}"),
        "right taken away" => SqlAsync($"DELETE FROM team_member WHERE user_id = {_ownerId}"),
        "another file" => PushAsync(("src/server.js", "listen(4000)")),
        _ => throw new ArgumentOutOfRangeException(nameof(what))
    };

    // === cancelled ===

    [Fact]
    public async Task ACancelledQuestion_IsNotAsked()
    {
        await SetUpAsync();
        await AskAsync();

        (await CancelAsync(_ownerId)).ShouldSatisfyAllConditions(a => a.Status.ShouldBe(PackageAdviceStatus.Failed), a => a.ResultCode.ShouldBe(PackageAdviceResultCodes.Cancelled));

        await RunQueuedAsync();

        Model.Requests.Count.ShouldBe(0);
    }

    [Fact]
    public async Task CancelledBetweenTwoCalls_NothingMoreIsSent_AndItStaysCancelled()
    {
        await SetUpAsync();
        await AskAsync();
        Model.After(1, () => CancelAsync(_ownerId));
        await RunQueuedAsync();

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Failed), r => r.ResultCode.ShouldBe(PackageAdviceResultCodes.Cancelled), r => r.InputTokens.ShouldBe(10));
        Model.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CancelledWhileTheModelAnswers_TheCallIsBrokenOff()
    {
        await SetUpAsync();
        await AskAsync();

        Model.Play = (_, ct) => PlayedModel.NeverEnding(ct);
        Model.After(0, () => CancelAsync(_ownerId));

        await RunQueuedAsync().WaitAsync(TimeSpan.FromSeconds(30));

        (await RowAsync()).ResultCode.ShouldBe(PackageAdviceResultCodes.Cancelled);
    }

    // === servers that stop ===

    [Fact]
    public async Task AServerThatStopsInOrder_GivesTheQuestionBackAtOnce_WithoutCountingIt()
    {
        await SetUpAsync();

        var id = (await AskAsync()).Id.Value;

        using var stopping = new CancellationTokenSource();

        Model.After(1, () => stopping.CancelAsync());

        await Record.ExceptionAsync(() => AnswerAsync(id, stopping.Token));

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Waiting), r => r.Failures.ShouldBe(0), r => r.LeaseOwner.ShouldBeNull());

        await SweepAsync();
        await RunQueuedAsync();

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Done), r => r.InputTokens.ShouldBe(40, "of both servers together"));
    }

    [Fact]
    public async Task AServerThatIsGone_IsFollowedByAnother_AtMostTwice()
    {
        await SetUpAsync();

        var id = (await AskAsync()).Id.Value;

        for (var lost = 1; lost <= 2; lost++)
        {
            await SqlAsync($"UPDATE package_advice SET status = 'Running', claim = claim + 1, failures = {lost - 1}, lease_until = now() - interval '1 second'");
            await SweepAsync();

            (await RowAsync()).Status.ShouldBe(PackageAdviceStatus.Running);
        }

        await AnswerAsync(id);

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Done), r => r.Failures.ShouldBe(2));

        await SqlAsync($"UPDATE package_advice SET status = 'Running', failures = 2, finished_date = NULL, lease_until = now() - interval '1 second'");
        await AnswerAsync(id);

        (await RowAsync()).Status.ShouldBe(PackageAdviceStatus.Running, "nobody takes it a fourth time");

        await SweepAsync();

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Failed), r => r.ResultCode.ShouldBe(PackageAdviceResultCodes.Stopped));
    }

    [Fact]
    public async Task AServerThatLostTheQuestion_WritesNothingOverTheOther()
    {
        await SetUpAsync();
        await AskAsync();
        Model.After(1, () => SqlAsync($"UPDATE package_advice SET claim = claim + 1, lease_until = now() + interval '1 hour'"));
        await RunQueuedAsync();

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(PackageAdviceStatus.Running), r => r.Claim.ShouldBe(2), r => r.ResultCode.ShouldBeNull());
        Model.Requests.Count.ShouldBe(1);
    }

    // === an answer that is there, and cannot be kept ===

    [Theory]
    [InlineData("40001", 2, PackageAdviceStatus.Done, null)]
    [InlineData("40001", 3, PackageAdviceStatus.Failed, PackageAdviceResultCodes.Stopped)]
    [InlineData("22P05", 99, PackageAdviceStatus.Failed, PackageAdviceResultCodes.Stopped)]
    public async Task AnAnswerThatCannotBeKept_IsNotAskedForAgain(string error, int times, PackageAdviceStatus status, string code)
    {
        await SetUpAsync();
        await AskAsync();
        await RefuseAnswersAsync(error, times);

        try
        {
            await RunQueuedAsync();
            await SweepAsync();
            await RunQueuedAsync();
        }
        finally
        {
            await SqlAsync($"DROP FUNCTION refuse_answer CASCADE");
            await SqlAsync($"DROP SEQUENCE refused_answers");
        }

        (await RowAsync()).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(status), r => r.ResultCode.ShouldBe(code), r => r.LeaseOwner.ShouldBeNull());
        Model.Requests.Count.ShouldBe(3, "the three calls of one question");
    }

    [Theory]
    [InlineData(false, 1, PackageAdviceStatus.Failed)]
    [InlineData(true, 2, PackageAdviceStatus.Waiting)]
    public async Task AFailureThatWouldBeTheSameAgain_EndsTheQuestion_AndOnlyAPassingOneIsTriedAgain(bool passes, int calls, PackageAdviceStatus status)
    {
        await SetUpAsync();
        await AskAsync();
        Model.Play = (_, _) => throw (passes ? new IOException("gone for a moment") : new InvalidOperationException("always"));
        await RunQueuedAsync();

        (await RowAsync()).Status.ShouldBe(status);

        await SweepAsync();
        await RunQueuedAsync();

        Model.Requests.Count.ShouldBe(calls);
    }

    [Fact]
    public async Task AFileWhoseNameTheDatabaseRefuses_CostsNothingTwice()
    {
        await SetUpAsync();
        await PushAsync(("package.json", "{}"), ("a\0/README.md", "hidden one"), ("src/server.js", "const port = env.PORT || 3000;"));
        await AskAsync();
        await RunQueuedAsync();

        (await RowAsync()).Status.ShouldBe(PackageAdviceStatus.Done);
        Model.Requests.Count.ShouldBe(3);
        Model.Requests[0].Messages.Single().Text.ShouldNotContain("hidden one");
    }

    // A sequence keeps counting when the statement it is used in is refused.
    private async Task RefuseAnswersAsync(string error, int times)
    {
        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync($"""
            CREATE SEQUENCE refused_answers;
            CREATE FUNCTION refuse_answer() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF nextval('refused_answers') <= {times} THEN RAISE EXCEPTION 'no' USING ERRCODE = '{error}'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER refuse_answer BEFORE UPDATE ON package_advice FOR EACH ROW WHEN (NEW.status = 'Done') EXECUTE FUNCTION refuse_answer();
            """));
    }

    // === what is left ===

    [Fact]
    public async Task OldFailedQuestions_AreDeleted_AndAnAnswerGoesWithItsVersion()
    {
        await SetUpAsync();
        await AskAsync();
        await CancelAsync(_ownerId);
        await SqlAsync($"UPDATE package_advice SET finished_date = now() - interval '8 days'");
        await AskAsync();
        await RunQueuedAsync();
        await SqlAsync($"UPDATE package_advice SET finished_date = now() - interval '8 days'");
        await SweepAsync();

        (await RowAsync()).Status.ShouldBe(PackageAdviceStatus.Done);

        await SqlAsync($"DELETE FROM builtin_package");

        (await CountAsync()).ShouldBe(0);
    }

    // ── The world ─────────────────────────────────────────

    private async Task SetUpAsync()
    {
        var store = await Run<IPackageStoreService, PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = "Disk", Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        _spaceId = (await AddAsync(new SpaceEntity { Name = "Space", Slug = $"s{Guid.NewGuid():N}"[..12], Json = "{}" })).Id;

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(_spaceId, CancellationToken.None));
        await PushAsync(("package.json", "{ \"name\": \"shop\" }"), ("src/server.js", "const port = env.PORT || 3000;"), ("docker-compose.yml", "services:\n  db:\n    environment:\n      DB_PASSWORD: correct-horse-staple\n"), (".env", "TOKEN=only-in-the-env-file"));
        await SetModelAsync();

        _ownerId = await AddPersonAsync(WhatAPublisherHolds);
    }

    private async Task<(int Space, int Person)> AddSpaceAsync()
    {
        var first = (_spaceId, _ownerId);

        _spaceId = (await AddAsync(new SpaceEntity { Name = $"s{Guid.NewGuid():N}"[..12], Slug = $"s{Guid.NewGuid():N}"[..12], Json = "{}" })).Id;

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(_spaceId, CancellationToken.None));
        await PushAsync(("server.js", "x"));

        var added = (_spaceId, await AddPersonAsync(WhatAPublisherHolds));

        (_spaceId, _ownerId) = first;

        return added;
    }

    private Task PushAsync(params (string Name, string Content)[] files) => PushAsync(files, PackageId);

    private Task PushAsync((string Name, string Content)[] files, string packageId)
    {
        var bytes = Zip(files);
        var command = new PushBuiltInPackageCommand { SpaceId = _spaceId, FileName = $"{packageId}.{Version}.zip", Version = Version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length, Replace = true };

        return Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(push => push.PushAsync(command, CancellationToken.None));
    }

    private static byte[] Zip((string Name, string Content)[] files)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(file.Name).Open());

                writer.Write(file.Content);
            }
        }

        return buffer.ToArray();
    }

    private Task SetModelAsync(string endpoint = $"https://{Provider}/v1?team=7", string model = "m1", bool enabled = true) => Run<IAssistantModelDataProvider>(async settings =>
    {
        await settings.SaveAsync(new SettingsRow { Enabled = enabled, Format = PlayedModel.Name, Endpoint = endpoint, Model = model, ApiKey = Key, Options = "{}" }, CancellationToken.None);
        await settings.RecordTestPassedAsync("tested", CancellationToken.None);
    });

    private Task CloseTheSpaceAsync() => SqlAsync($"INSERT INTO space_agent_policy (space_id, agent_access, medium_risk_mode, created_date, created_by, last_modified_date, last_modified_by) VALUES ({_spaceId}, {(short)AgentAccess.Disabled}, 1, now(), 1, now(), 1)");

    private async Task<int> AddPersonAsync(IEnumerable<Permission> holds)
    {
        var name = $"person-{Guid.NewGuid():N}";
        var account = await AddAsync(new UserAccount { UserName = name, NormalizedUserName = name.ToUpperInvariant(), DisplayName = "Person", PasswordHash = "-" });

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = name, SpaceId = _spaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = account.Id });

            var role = new UserRole { Name = name, IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, holds.Select(p => p.ToString()).ToList());
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = _spaceId });
        });

        return account.Id;
    }

    private async Task<T> AddAsync<T>(T entity) where T : class, IEntity
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(entity);
            await unitOfWork.SaveChangesAsync();
        });

        return entity;
    }

    private Task SqlAsync(FormattableString sql) => Run<SquidDbContext>(db => db.Database.ExecuteSqlAsync(sql));

    private Task<PackageAdvice> RowAsync() => Run<IRepository, PackageAdvice>(r => r.QueryNoTracking<PackageAdvice>().OrderByDescending(a => a.Id).FirstAsync());

    private Task<int> CountAsync() => Run<IRepository, int>(r => r.QueryNoTracking<PackageAdvice>().CountAsync());

    // ── What people and servers send ──────────────────────

    private async Task<PackageAdviceDto> AskAsync(int? userId = null, string packageId = PackageId, Action<RequestPackageAdviceCommand> change = null, int? spaceId = null)
    {
        var sha = await Run<IRepository, string>(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == packageId && p.SpaceId == (spaceId ?? _spaceId)).Select(p => p.Sha256).SingleAsync());
        var command = new RequestPackageAdviceCommand { SpaceId = spaceId ?? _spaceId, PackageId = packageId, Version = Version, PackageSha256 = sha, Provider = Provider, Model = "m1" };

        change?.Invoke(command);

        return await AsAsync(userId ?? _ownerId, async mediator => (await mediator.SendAsync<RequestPackageAdviceCommand, RequestPackageAdviceResponse>(command)).Data);
    }

    private Task<PackageAdviceDto> CancelAsync(int userId) => AsAsync(userId, async mediator => (await mediator.SendAsync<CancelPackageAdviceCommand, CancelPackageAdviceResponse>(new CancelPackageAdviceCommand { SpaceId = _spaceId, PackageId = PackageId, Version = Version })).Data);

    private Task<PackageAdviceDto> GetAsync(int? userId = null) => AsAsync(userId ?? _ownerId, async mediator => (await mediator.RequestAsync<GetPackageAdviceRequest, GetPackageAdviceResponse>(new GetPackageAdviceRequest { SpaceId = _spaceId, PackageId = PackageId, Version = Version })).Data);

    // A request of the person: the identity the authentication handlers build, on a flow and in a scope of its own.
    private Task<T> AsAsync<T>(int userId, Func<IMediator, Task<T>> send)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => SendAsync(userId, send));
    }

    private async Task<T> SendAsync<T>(int userId, Func<IMediator, Task<T>> send)
    {
        var account = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == userId).SingleAsync());

        CurrentScope.Resolve<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(UserSessionClaims.Of(account), AuthenticationSchemeConstants.JwtSessionAuthenticationType)) };

        await using var scope = CurrentScope.BeginLifetimeScope();

        return await send(scope.Resolve<IMediator>());
    }

    private Task AnswerAsync(int adviceId, CancellationToken ct = default) => Run<IMediator>(mediator => mediator.SendAsync<AnswerPackageAdviceCommand, AnswerPackageAdviceResponse>(new AnswerPackageAdviceCommand { AdviceId = adviceId }, ct));

    private Task SweepAsync() => Run<IMediator>(mediator => mediator.SendAsync<SweepPackageAdviceCommand, SweepPackageAdviceResponse>(new SweepPackageAdviceCommand()));

    private async Task RunQueuedAsync()
    {
        var jobs = Jobs.EnqueuedJobs.OfType<Expression<Func<IMediator, Task>>>().ToList();

        Jobs.EnqueuedJobs.Clear();

        foreach (var job in jobs) await Run<IMediator>(job.Compile());
    }

    /// <summary>Reads the start file, suggests the port that stands in it, and is done; a test may play something else, or have something happen after a call.</summary>
    public sealed class PlayedModel : IModelClient
    {
        public const string Name = "played";

        private readonly object _lock = new();
        private (int Call, Func<Task> Do) _after;

        public List<ModelRequest> Requests { get; } = [];

        public Func<int, CancellationToken, IAsyncEnumerable<ModelStreamEvent>> Play { get; set; }

        public string Kind => Name;

        public AssistantModelFormatDescriptor Describe() => new() { Kind = Name, DisplayName = Name };

        public void Reset()
        {
            Requests.Clear();
            (Play, _after) = (null, default);
        }

        /// <summary>After the call of that number, or, for 0, when the first one has begun.</summary>
        public void After(int call, Func<Task> doThis) => _after = (call, doThis);

        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            int call;

            lock (_lock)
            {
                Requests.Add(request);
                call = Requests.Count;
            }

            if (_after is { Call: 0, Do: { } begun }) await begun();

            await foreach (var part in (Play ?? Usual)(call, ct)) yield return part;

            if (_after.Call != call || _after.Do is not { } then) yield break;

            _after = default;

            await then();
        }

        private async IAsyncEnumerable<ModelStreamEvent> Usual(int call, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();

            var said = Requests[call - 1].Messages.Count(m => m.Role == ModelRole.Assistant);

            ModelToolCall[] calls = said switch
            {
                0 => [new ModelToolCall("1", "read_file", "{\"path\":\"src/server.js\"}")],
                1 => [new ModelToolCall("2", "propose", "{\"kind\":\"port\",\"value\":\"3000\",\"file\":\"src/server.js\",\"line\":1,\"quote\":\"|| 3000\",\"reason\":\"It listens there.\"}")],
                _ => []
            };

            yield return new ModelFinished(ModelMessage.FromAssistant(calls.Length == 0 ? "done" : null, calls), calls.Length == 0 ? ModelStopReason.EndTurn : ModelStopReason.ToolUse, new ModelUsage(10, 5));
        }

        public static async IAsyncEnumerable<ModelStreamEvent> NeverEnding([EnumeratorCancellation] CancellationToken ct = default)
        {
            while (true)
            {
                await Task.Delay(20, ct);

                yield return new ModelTextDelta("x");
            }
        }
    }
}
