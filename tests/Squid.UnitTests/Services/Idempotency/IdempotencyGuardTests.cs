using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Handlers.CommandHandlers.Idempotency;
using Squid.Core.Services.Idempotency;
using Squid.Core.Settings.Idempotency;
using Squid.Message.Attributes;
using Squid.Message.Commands.Idempotency;
using Squid.Message.Enums.Idempotency;
using Squid.Message.Response;

namespace Squid.UnitTests.Services.Idempotency;

/// <summary>
/// What idempotency relies on staying put: every secret a response carries is marked so the table never stores it, the persisted status values,
/// the header names and defaults, and the purge job being a thin dispatcher.
/// </summary>
public class IdempotencyGuardTests
{
    // A *Hint is the few leading characters every key list shows by design, not the secret.
    private static readonly Regex SecretName = new("^(?!.*Hint$).*(ApiKey|Password|Token|Secret|PrivateKey)", RegexOptions.Compiled);

    [Fact]
    public void EverySecretNamedStringInAResponse_IsMarkedSecretField()
    {
        var unmarked = ResponseTypes().SelectMany(ReachableTypes).Distinct().SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)).Where(p => p.PropertyType == typeof(string) && SecretName.IsMatch(p.Name) && !p.IsDefined(typeof(SecretFieldAttribute), true)).Select(p => $"{p.DeclaringType!.Name}.{p.Name}").Distinct().ToList();

        unmarked.ShouldBeEmpty("a response property named like a secret must be [SecretField], or a replayed response would be stored in plain text in idempotency_record");
    }

    [Fact]
    public void ResponseScan_SeesTheKnownSecretResponses()
    {
        ResponseTypes().SelectMany(ReachableTypes).ShouldContain(typeof(Squid.Message.Commands.Account.CreateUserApiKeyResponseData));
        ResponseTypes().SelectMany(ReachableTypes).ShouldContain(typeof(Squid.Message.Commands.Account.CreateApiKeyResponseData));
    }

    [Fact]
    public void PersistedStatusValues_ArePinned()
    {
        ((short)IdempotencyRecordStatus.InProgress).ShouldBe((short)1);
        ((short)IdempotencyRecordStatus.Completed).ShouldBe((short)2);
    }

    [Fact]
    public void HeaderNames_ArePinned()
    {
        IdempotencyHeaders.Key.ShouldBe("Idempotency-Key");
        IdempotencyHeaders.Replayed.ShouldBe("Idempotent-Replayed");
        IdempotencyHeaders.MaxKeyLength.ShouldBe(128);
    }

    [Fact]
    public void Defaults_AreADayOfRetention_AndAFiveMinuteLock()
    {
        var setting = new IdempotencySetting();

        setting.Retention.ShouldBe(TimeSpan.FromHours(24));
        setting.LockTimeout.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task PurgeJob_OnlyDispatchesThePurgeCommand_Hourly()
    {
        var mediator = new Mock<Mediator.Net.IMediator>();
        var job = new IdempotencyPurgeRecurringJob(mediator.Object);

        await job.Execute();

        job.JobId.ShouldBe("idempotency-record-purge");
        job.CronExpression.ShouldBe("0 * * * *");
        mediator.Verify(m => m.SendAsync<PurgeIdempotencyRecordsCommand, PurgeIdempotencyRecordsResponse>(It.IsAny<PurgeIdempotencyRecordsCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        mediator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PurgeHandler_AnswersWhatTheServicePurged_AndPurgesTheExpiredPlanApprovalsToo()
    {
        var service = new Mock<IIdempotencyService>();
        var approvals = new Mock<Squid.Core.Services.Plans.Approvals.IPlanApprovals>();
        service.Setup(s => s.PurgeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(4);

        var response = await new PurgeIdempotencyRecordsCommandHandler(service.Object, approvals.Object).Handle(new ReceiveContext<PurgeIdempotencyRecordsCommand>(new PurgeIdempotencyRecordsCommand()), CancellationToken.None);

        response.Data.Purged.ShouldBe(4);
        approvals.Verify(a => a.PurgeExpiredAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static IEnumerable<Type> ResponseTypes() => typeof(SquidResponse).Assembly.GetTypes().Where(t => t.IsClass && typeof(SquidResponse).IsAssignableFrom(t));

    // The response type and every Squid.Message type reachable through its properties, lists and dictionaries included.
    private static IEnumerable<Type> ReachableTypes(Type root)
    {
        var seen = new HashSet<Type>();
        var pending = new Stack<Type>([root]);

        while (pending.Count > 0)
        {
            var type = pending.Pop();

            if (type.Assembly != typeof(SquidResponse).Assembly || !seen.Add(type)) continue;

            foreach (var next in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).SelectMany(p => Unwrap(p.PropertyType))) pending.Push(next);
        }

        return seen;
    }

    private static IEnumerable<Type> Unwrap(Type type) => type.IsGenericType ? type.GetGenericArguments().SelectMany(Unwrap).Append(type) : type.IsArray ? Unwrap(type.GetElementType()!) : [type];
}
