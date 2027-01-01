using System.IO;
using System.Linq;
using Mediator.Net.Contracts;
using Mediator.Net.Context;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Middlewares.Logging;
using Squid.Message.Attributes;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.Plans;
using Squid.Message.Models.Account;
using Squid.Message.Models.Plans;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Requests.Account;

namespace Squid.UnitTests.Middlewares;

public class LoggerSpecificationTests
{
    public static IEnumerable<object[]> MfaMessages()
    {
        yield return [
            new LoginRequest { UserName = "alice", Password = "private-password" },
            new LoginResponse { Data = new() { Stage = "mfa-required", ChallengeToken = "private-token" } },
            "mfa-required"
        ];
        yield return [
            new CompletePasswordChangeChallengeCommand { ChallengeToken = "private-token", NewPassword = "private-password" },
            new CompletePasswordChangeChallengeResponse { Data = new() { Stage = "enrollment-required", ChallengeToken = "private-next" } },
            "enrollment-required"
        ];
        yield return [
            new StartMfaEnrollmentCommand { ChallengeToken = "private-token" },
            new StartMfaEnrollmentResponse { Data = new() { FactorType = "totp", ManualEntryKey = "private-manual", OtpAuthUri = "private-uri" } },
            "totp"
        ];
        yield return [
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "private-token", Code = "private-code" },
            new ConfirmMfaEnrollmentResponse { Data = new() { AccessToken = "private-jwt", RecoveryCodes = ["private-first", "private-second"] } },
            "authenticated"
        ];
        yield return [
            new VerifyMfaChallengeCommand { ChallengeToken = "private-token", RecoveryCode = "private-recovery", Code = "private-code" },
            new VerifyMfaChallengeResponse { Data = new() { AccessToken = "private-jwt" } },
            "authenticated"
        ];
        yield return [
            new RotateMfaRecoveryCodesCommand { CurrentPassword = "private-password", Code = "private-code" },
            new RotateMfaRecoveryCodesResponse { Data = new() { RecoveryCodes = ["private-rotated"] } },
            nameof(RotateMfaRecoveryCodesCommand)
        ];
        yield return [
            new UpdateAuthenticationSettingsCommand { OperatorVerificationCode = "private-operator" },
            new UpdateAuthenticationSettingsResponse { Data = new AuthenticationSettingsDto { SupportedFactorTypes = ["totp"] } },
            "totp"
        ];
    }

    [Theory]
    [MemberData(nameof(MfaMessages))]
    public async Task MfaMessages_KeepOperationContextWithoutLoggingSecrets(IMessage message, object response, string visible)
    {
        var (sink, context, sut) = CreateHarness(message);
        context.SetupGet(c => c.Result).Returns(response);

        await sut.BeforeExecute(context.Object, CancellationToken.None);
        await sut.AfterExecute(context.Object, CancellationToken.None);

        sink.Events.Count.ShouldBe(2);
        var rendered = string.Join("\n", sink.Events.Select(e => e.RenderMessage()));
        rendered.ShouldContain(visible);
        rendered.ShouldNotContain("private-");
    }

    [Fact]
    public async Task BeforeExecute_WhenUploadingOctopusArchive_DoesNotLogPasswordOrContent()
    {
        const string password = "octopus-import-password";
        var sink = new CollectingSink();
        var logger = new LoggerConfiguration()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(new UploadOctopusImportCommand
        {
            SpaceId = 7,
            Password = password,
            FileName = "export.zip",
            ContentType = "application/zip",
            SizeBytes = 123,
            Content = new MemoryStream([1, 2, 3])
        });
        var sut = new LoggerSpecification<IContext<IMessage>>(logger);

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain(password);
        rendered.ShouldNotContain("Password", Case.Insensitive);
        rendered.ShouldNotContain("Content:", Case.Insensitive);
        rendered.ShouldContain("export.zip");
    }

    // The body is the package itself: logging it would read the upload before it is stored.
    [Fact]
    public async Task BeforeExecute_WhenUploadingAnAppVersion_LogsWhatItIs_AndLeavesTheFileAlone()
    {
        var content = new Mock<Stream>(MockBehavior.Strict);
        var (sink, context, sut) = CreateHarness(new PushAppVersionCommand { SpaceId = 7, ProjectId = 12, Version = "1.2.0", FileName = "shop.zip", DeclaredSizeBytes = 3, Content = content.Object });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldContain("shop.zip");
        rendered.ShouldContain("1.2.0");
        rendered.ShouldNotContain("Content:", Case.Insensitive);
        content.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task BeforeExecute_WhenCreatingCertificate_RedactsCertificateDataAndPassword()
    {
        const string certificateData = "base64-certificate-data";
        const string password = "certificate-password";
        var (sink, context, sut) = CreateHarness(new CreateCertificateCommand
        {
            Name = "Production Certificate",
            SpaceId = 7,
            CertificateData = certificateData,
            Password = password
        });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldContain("Production Certificate");
        rendered.ShouldNotContain(certificateData);
        rendered.ShouldNotContain(password);
    }

    // Task log reads are polled; the lines are already stored, so the response is logged as counts and cursors.
    [Fact]
    public async Task AfterExecute_TaskLogReads_LogACountAndTheCursor_NotTheLines()
    {
        const string line = "a-line-that-is-already-in-the-task-log";
        var (sink, context, sut) = CreateHarness(new Squid.Message.Requests.Deployments.ServerTask.WaitServerTaskProgressRequest { TaskId = 1 });
        context.SetupGet(c => c.Result).Returns(new Squid.Message.Requests.Deployments.ServerTask.WaitServerTaskProgressResponse { Data = new Squid.Message.Models.Deployments.ServerTask.ServerTaskProgressUpdateDto { State = "Executing", NextSequenceNumber = 9, NewLines = [new() { SequenceNumber = 9, MessageText = line }] } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain(line);
        rendered.ShouldContain("Lines: 1");
        rendered.ShouldContain("NextSequenceNumber: 9");

        context.SetupGet(c => c.Result).Returns(new Squid.Message.Requests.Deployments.ServerTask.GetServerTaskLogsResponse { Data = new Squid.Message.Models.Deployments.ServerTask.ServerTaskLogPageDto { Items = [new() { SequenceNumber = 3, MessageText = line }], NextAfterSequenceNumber = 3 } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        sink.Events.Last().RenderMessage().ShouldNotContain(line);
    }

    // Which events are too long is for the log's own system to decide, not for what writes to it.
    [Fact]
    public async Task AfterExecute_LogsALongAnswerInFull()
    {
        var projects = Enumerable.Range(1, 2000).Select(id => new Squid.Message.Models.Deployments.Project.ProjectDto { Id = id, Name = $"project-{id}." }).ToList();
        var (sink, context, sut) = CreateHarness(new Squid.Message.Requests.Deployments.Project.ListProjectsRequest());
        context.SetupGet(c => c.Result).Returns(new Squid.Message.Requests.Deployments.Project.ListProjectsResponse { Data = new Squid.Message.Response.PagedResult<Squid.Message.Models.Deployments.Project.ProjectDto> { Items = projects, TotalCount = projects.Count } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldContain("project-1.");
        rendered.ShouldContain("project-2000.");
    }

    [Fact]
    public async Task AfterExecute_WhenResponseContainsApiKey_RedactsApiKey()
    {
        const string apiKey = "api-key-secret-value";
        var (sink, context, sut) = CreateHarness(new CreateApiKeyCommand { Description = "CI" });
        context.SetupGet(c => c.Result).Returns(new CreateApiKeyResponse
        {
            Data = new CreateApiKeyResponseData
            {
                Id = 1,
                ApiKey = apiKey,
                Description = "CI"
            }
        });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldContain("CI");
        rendered.ShouldNotContain(apiKey);
    }

    public static IEnumerable<object[]> ServerSourceCommands()
    {
        yield return [new ProbeOctopusServerCommand { SpaceId = 7, ServerUrl = "https://octopus.example.com:8443/octo?apikey=API-INURL", ApiKey = "API-SECRETKEY123" }];
        yield return [new ConnectOctopusImportCommand { SpaceId = 7, ServerUrl = "https://octopus.example.com:8443/octo?apikey=API-INURL", ApiKey = "API-SECRETKEY123", OctopusSpaceId = "Spaces-1" }];
        yield return [new FetchOctopusImportHistoryCommand { SpaceId = 7, SessionId = Guid.NewGuid(), ServerUrl = "https://octopus.example.com:8443/octo?apikey=API-INURL", ApiKey = "API-SECRETKEY123", OctopusSpaceId = "Spaces-1" }];
    }

    [Theory]
    [MemberData(nameof(ServerSourceCommands))]
    public async Task ProbeAndFetch_ApiKeyNeverLogged(IMessage command)
    {
        var (sink, context, sut) = CreateHarness(command);

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain("API-SECRETKEY123");
        rendered.ShouldNotContain("API-INURL");
        rendered.ShouldNotContain("/octo");
        rendered.ShouldContain("octopus.example.com:8443");
    }

    private const string BootstrapKey = "bootstrap-key-in-script-value";

    public static IEnumerable<object[]> InstallScriptResponses()
    {
        yield return [new GenerateTentacleInstallScriptCommand { MachineName = "web-1" }, new GenerateTentacleInstallScriptResponse { Data = new GenerateTentacleInstallScriptData { ServerThumbprint = "THUMB-SHOWN", Scripts = [new TentacleInstallScript { Label = "Linux (bash)", Content = $"install --apiKey=\"{BootstrapKey}\"" }] } }, new[] { "THUMB-SHOWN", "Linux (bash)" }];
        yield return [new GenerateKubernetesAgentInstallScriptCommand { AgentName = "k8s-1" }, new GenerateKubernetesAgentInstallScriptResponse { Data = new GenerateKubernetesAgentInstallScriptData { SubscriptionId = "subscription-shown", NfsCsiDriverRequired = true, AgentInstallScript = $"helm upgrade --set bootstrap.apiKey=\"{BootstrapKey}\"" } }, new[] { "subscription-shown" }];
    }

    [Theory]
    [MemberData(nameof(InstallScriptResponses))]
    public async Task AfterExecute_WhenAnInstallScriptCarriesTheBootstrapKey_LeavesTheScriptOut_AndLogsTheRest(IMessage command, object response, string[] shown)
    {
        var (sink, context, sut) = CreateHarness(command);
        context.SetupGet(c => c.Result).Returns(response);

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain(BootstrapKey);
        foreach (var value in shown) rendered.ShouldContain(value);
    }

    [Fact]
    public async Task AfterExecute_WhenAPlanAppliedAnInstallScriptOperation_LeavesTheNestedScriptOut()
    {
        var data = new GenerateTentacleInstallScriptData { ServerThumbprint = "THUMB-SHOWN", Scripts = [new TentacleInstallScript { Label = "Linux (bash)", Content = $"install --apiKey=\"{BootstrapKey}\"" }] };
        var (sink, context, sut) = CreateHarness(new ApplyPlanCommand());
        context.SetupGet(c => c.Result).Returns(new ApplyPlanResponse { Data = new ApplyPlanResultDto { PlanId = "plan-shown", Operations = [new PlanOperationResultDto { Ref = "script", Data = data }] } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain(BootstrapKey);
        rendered.ShouldContain("plan-shown");
        rendered.ShouldContain("THUMB-SHOWN");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterExecute_WhenAnUploadTicketIsIssued_LogsItsExpiry_NeverTheUrlOrTheCurl(bool forAnApp)
    {
        const string ticket = "squ1.ticket-in-url.signature";
        var expiresAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var (sink, context, sut) = CreateHarness(new Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand());
        var data = new Squid.Message.Commands.BuiltInPackages.PackageUploadTicketDto { UploadUrl = $"https://squid/api/v2/package-uploads/{ticket}", PageUrl = $"https://squid/uploads/{ticket}", Method = "POST", Curl = $"curl '{ticket}'", ExpiresAt = expiresAt };
        context.SetupGet(c => c.Result).Returns(forAnApp ? new CreateAppUploadTicketResponse { Data = data } : new Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketResponse { Data = data });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain(ticket);
        rendered.ShouldContain("2026");
        rendered.ShouldContain("POST");
    }

    [Fact]
    public async Task AfterExecute_LeavesTheResponseTheCallerGetsUntouched()
    {
        var script = new TentacleInstallScript { Label = "Linux (bash)", Content = $"install --apiKey=\"{BootstrapKey}\"" };
        var (_, context, sut) = CreateHarness(new GenerateTentacleInstallScriptCommand());
        context.SetupGet(c => c.Result).Returns(new GenerateTentacleInstallScriptResponse { Data = new GenerateTentacleInstallScriptData { Scripts = [script] } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        script.Content.ShouldBe($"install --apiKey=\"{BootstrapKey}\"");
    }

    [Fact]
    public async Task BeforeExecute_LeavesOutSecretFields_NestedAndInCollections_AndSecretWhenFieldsWhoseFlagIsSet()
    {
        var (sink, context, sut) = CreateHarness(new MarkedCommand
        {
            Name = "top-shown",
            Hidden = "top-hidden",
            Child = new MarkedPart { Label = "nested-shown", Hidden = "nested-hidden" },
            Parts = [new MarkedPart { Label = "listed-shown", Hidden = "listed-hidden" }],
            Notes = [new FlaggedNote { Flag = true, Note = "flagged-note" }, new FlaggedNote { Flag = false, Note = "plain-note" }]
        });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain("top-hidden");
        rendered.ShouldNotContain("nested-hidden");
        rendered.ShouldNotContain("listed-hidden");
        rendered.ShouldNotContain("flagged-note");
        rendered.ShouldContain("top-shown");
        rendered.ShouldContain("nested-shown");
        rendered.ShouldContain("listed-shown");
        rendered.ShouldContain("plain-note");
    }

    // Logged before anything has looked at it, so also a command that is refused for the secret in it. In a plan it is JSON without a type.
    [Theory]
    [MemberData(nameof(RequestsWithAPart))]
    public async Task BeforeExecute_ThePartsOfAnApp_AreLoggedWithoutWhatTheyAreStartedWith(IMessage message, string shown)
    {
        var (sink, context, sut) = CreateHarness(message);

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();
        rendered.ShouldNotContain("hunter2");
        rendered.ShouldContain(shown);
        rendered.ShouldContain("not logged");
    }

    public static TheoryData<IMessage, string> RequestsWithAPart()
    {
        var publish = new Squid.Message.Commands.Publishing.PublishPackageCommand { PackageId = "Acme.Web", Parts = [new() { Name = "worker", Command = "work --password hunter2" }] };
        var operation = new PlanOperationDto { OperationId = "PublishPackage", Body = System.Text.Json.JsonSerializer.SerializeToElement(publish) };

        return new() { { publish, "worker" }, { new Squid.Message.Requests.Plans.CreatePlanRequest { Operations = [operation] }, "PublishPackage" }, { new ApplyPlanCommand { Operations = [operation] }, "PublishPackage" } };
    }

    // What an app wrote before it failed may hold what no rule finds: a person reads it, our log does not get it.
    [Fact]
    public async Task WhatIsShownOfAFailedPublish_AndTheAnswer_AreNotLogged()
    {
        var (sink, context, sut) = CreateHarness(new Squid.Message.Requests.Publishing.GetFailureAdviceRequest { ProjectId = 7, TaskId = 9 });
        var advice = new Squid.Message.Models.Publishing.FailureAdviceDto { TextSha256 = "abc123", Text = "1| horse", Explanation = new() { Text = "battery", Quote = "staple" }, Proposals = [new() { Value = "zebra", Reason = "lion" }] };

        context.SetupGet(c => c.Result).Returns(new Squid.Message.Requests.Publishing.GetFailureAdviceResponse { Data = advice });
        await sut.AfterExecute(context.Object, CancellationToken.None);

        var logged = string.Join(' ', sink.Events.Single().Properties.Values);

        logged.ShouldContain("abc123");
        foreach (var word in new[] { "horse", "battery", "staple", "zebra", "lion" }) logged.ShouldNotContain(word);
    }

    // An agent writes the command into its plan: as a secret field the plan would be refused, and whoever approves could not read it.
    [Fact]
    public void ThePartsCommand_IsNoSecretField()
    {
        var command = typeof(Squid.Message.Models.Publishing.AppPart).GetProperty("Command")!;

        Attribute.IsDefined(command, typeof(NotLoggedAttribute)).ShouldBeTrue();
        Attribute.IsDefined(command, typeof(SecretFieldAttribute)).ShouldBeFalse();
    }

    private sealed class MarkedCommand : ICommand
    {
        public string Name { get; set; }

        [SecretField] public string Hidden { get; set; }

        public MarkedPart Child { get; set; }

        public List<MarkedPart> Parts { get; set; }

        public List<FlaggedNote> Notes { get; set; }
    }

    private sealed class MarkedPart
    {
        public string Label { get; set; }

        [SecretField] public string Hidden { get; set; }
    }

    private sealed class FlaggedNote
    {
        public bool Flag { get; set; }

        [SecretWhen(nameof(Flag))] public string Note { get; set; }
    }

    private static (CollectingSink Sink, Mock<IContext<IMessage>> Context, LoggerSpecification<IContext<IMessage>> Sut)
        CreateHarness(IMessage message)
    {
        var sink = new CollectingSink();
        var logger = new LoggerConfiguration()
            .WriteTo.Sink(sink)
            .CreateLogger();
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(message);

        return (sink, context, new LoggerSpecification<IContext<IMessage>>(logger));
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
