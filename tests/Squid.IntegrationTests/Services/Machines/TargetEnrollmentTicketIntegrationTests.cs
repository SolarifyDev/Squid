using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Settings.Machines;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Machines;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Integration tier: target enrollment tickets over the real Postgres schema (the additive <c>target_enrollment_ticket_use</c> table) and the
/// real container wiring. A ticket is taken once across scopes (each write on its own connection), eight racing registrations take it once, a
/// failed first use gives it back and a completed one keeps it with its target. Through the real registration service, the gate holds a ticketed
/// registration to a new target on its first use and to that same target afterwards, and audits the enrollment.
/// </summary>
public class TargetEnrollmentTicketIntegrationTests : IntegrationTestBase<TargetEnrollmentTicketIntegrationTests>
{
    public TargetEnrollmentTicketIntegrationTests() : base("TargetEnrollmentTicket", "squid_it_target_enrollment_ticket")
    {
    }

    // ── Single use ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ATicket_IsTakenOnce_AcrossScopes_GivenBackWhileInProgress_ThenKeptWithItsTarget()
    {
        var ticket = Ticket([1]);

        (await TakeAsync(ticket)).ShouldBeTrue();
        (await TakeAsync(ticket)).ShouldBeFalse("another scope, another DbContext and connection: the row already holds it");
        (await FindAsync(ticket)).ShouldBe(new TargetEnrollmentTicketUse(null));

        await Run<ITargetEnrollmentTicketUses>(u => u.ReleaseAsync(ticket, CancellationToken.None));

        (await FindAsync(ticket)).ShouldBeNull();
        (await TakeAsync(ticket)).ShouldBeTrue("a failed first use gives the ticket back");

        await Run<ITargetEnrollmentTicketUses>(u => u.CompleteAsync(ticket, 42, CancellationToken.None));
        await Run<ITargetEnrollmentTicketUses>(u => u.ReleaseAsync(ticket, CancellationToken.None));

        (await FindAsync(ticket)).ShouldBe(new TargetEnrollmentTicketUse(42), "a completed ticket is never given back");
        (await TakeAsync(ticket)).ShouldBeFalse();
    }

    [Fact]
    public async Task EightRacingRegistrations_TakeATicketExactlyOnce()
    {
        var ticket = Ticket([1]);
        using var start = new ManualResetEventSlim(false);

        var racers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { start.Wait(); return await TakeAsync(ticket); })).ToList();

        start.Set();

        (await Task.WhenAll(racers)).Count(taken => taken).ShouldBe(1);
    }

    // ── Through the real registration ───────────────────────────────────────

    [Fact]
    public async Task ATakeThatNeverCompleted_IsGivenUpAfterTheLease()
    {
        var ticket = Ticket([1]);

        (await TakeAsync(ticket)).ShouldBeTrue();
        (await TakeAsync(ticket)).ShouldBeFalse("within the lease the first registration still holds it");

        await AgeTakeAsync(ticket, TimeSpan.FromMinutes(TargetEnrollmentSetting.DefaultTakeLeaseMinutes + 1));

        (await FindAsync(ticket)).ShouldBeNull("a take past its lease holds nothing");
        (await TakeAsync(ticket)).ShouldBeTrue("the installer can run again while the ticket lives");
    }

    [Fact]
    public async Task ARevokedTicket_CannotBeTaken_UsedOrNot_AndOnlyItsSpaceRevokesIt()
    {
        var unused = Ticket([1]);
        var enrolled = Ticket([1]);

        await TakeAsync(enrolled);
        await Run<ITargetEnrollmentTicketUses>(u => u.CompleteAsync(enrolled, 42, CancellationToken.None));

        (await RevokeAsync(enrolled.Id, spaceId: 2)).ShouldBeNull("a ticket of space 1 is not found from space 2");
        (await RevokeAsync(unused.Id, spaceId: 1)).ShouldNotBeNull();
        (await RevokeAsync(enrolled.Id, spaceId: 1)).MachineId.ShouldBe(42);

        (await TakeAsync(unused)).ShouldBeFalse();
        (await FindAsync(unused)).IsRevoked.ShouldBeTrue();
        (await FindAsync(enrolled)).ShouldSatisfyAllConditions(u => u.MachineId.ShouldBe(42), u => u.IsRevoked.ShouldBeTrue());
    }

    // ── Through the real registration ───────────────────────────────────────

    [Fact]
    public async Task ATicketedRegistration_EnrollsANewTarget_ThenOnlyThatTargetAgain_KeepingItsPlacementAndCertificate()
    {
        var environment = await CreateEnvironmentAsync();
        var other = await CreateEnvironmentAsync();
        var ticket = Ticket([environment.Id]);
        var subscription = Guid.NewGuid().ToString("N");

        var first = await RegisterAsync(ticket, Polling(subscription, environment.Name, "AA01"));
        var again = await RegisterAsync(ticket, Polling(subscription, other.Name, "AA01", roles: "admin"));

        again.ShouldBe(first);
        (await FindAsync(ticket)).ShouldBe(new TargetEnrollmentTicketUse(first));
        (await Run<IRepository, Machine>(r => r.QueryNoTracking<Machine>(m => m.Id == first).SingleAsync())).ShouldSatisfyAllConditions(m => m.EnvironmentIds.ShouldBe($"[{environment.Id}]"), m => m.Roles.ShouldBe("[\"web\"]"));
        (await Run<IRepository, Event>(r => r.QueryNoTracking<Event>(e => e.Category == EventCategory.TargetEnrolled && e.MachineId == first).SingleAsync())).ReferencesJson.ShouldContain(ticket.Id);
        await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => RegisterAsync(ticket, Polling(subscription, environment.Name, "AA02")));
        await Should.ThrowAsync<TargetEnrollmentTicketUsedException>(() => RegisterAsync(ticket, Polling(Guid.NewGuid().ToString("N"), environment.Name, "AA03")));
    }

    [Fact]
    public async Task AFirstUse_OfATargetThatExists_IsRefusedByTheRegistration_AndGivesTheTicketBack()
    {
        var environment = await CreateEnvironmentAsync();
        var subscription = Guid.NewGuid().ToString("N");
        var existing = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterTentaclePollingAsync(Polling(subscription, environment.Name, "BB01")));
        var ticket = Ticket([environment.Id]);

        await Should.ThrowAsync<TargetEnrollmentOutsideTicketException>(() => RegisterAsync(ticket, Polling(subscription, environment.Name, "EVIL")));

        (await FindAsync(ticket)).ShouldBeNull();
        (await Run<IRepository, Machine>(r => r.QueryNoTracking<Machine>(m => m.Id == existing.MachineId).SingleAsync())).Endpoint.ShouldContain("BB01");
    }

    // As the pipe runs it: the gate holds the submitted registration, the registration service asks it about the target it found, then the gate completes.
    private async Task<int> RegisterAsync(TargetEnrollmentTicketPayload ticket, RegisterTentaclePollingCommand command)
    {
        var machineId = 0;

        await Run<IHttpContextAccessor, ITargetEnrollmentGate, IMachineRegistrationService>(async (http, gate, registrations) =>
        {
            http.HttpContext = new DefaultHttpContext();
            http.HttpContext.Features.Set<ITargetEnrollmentTicketFeature>(new TargetEnrollmentTicketFeature(new TargetEnrollmentTicketCaller(ticket, 8888, "owner", false)));

            try
            {
                await gate.BeginAsync(command, CancellationToken.None);

                var registered = await registrations.RegisterTentaclePollingAsync(command);

                await gate.CompleteAsync(new RegisterMachineResponse { Data = registered }, CancellationToken.None);

                machineId = registered.MachineId;
            }
            catch
            {
                await gate.AbandonAsync();
                throw;
            }
            finally
            {
                http.HttpContext = null;
            }
        });

        return machineId;
    }

    private Task<bool> TakeAsync(TargetEnrollmentTicketPayload ticket) => Run<ITargetEnrollmentTicketUses, bool>(u => u.TryTakeAsync(ticket, CancellationToken.None));

    private Task<TargetEnrollmentTicketUse> FindAsync(TargetEnrollmentTicketPayload ticket) => Run<ITargetEnrollmentTicketUses, TargetEnrollmentTicketUse>(u => u.FindAsync(ticket.Id, CancellationToken.None));

    // A session's ticket (no API key) of the internal user the integration container acts as.
    private static TargetEnrollmentTicketPayload Ticket(List<int> environmentIds) => new() { Id = Guid.NewGuid().ToString("N"), UserId = 8888, SpaceId = 1, Kind = CommunicationStyle.TentaclePolling, EnvironmentIds = environmentIds, Roles = ["web"], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds() };

    private static RegisterTentaclePollingCommand Polling(string subscription, string environment, string thumbprint, string roles = "web") => new() { MachineName = $"tentacle-{subscription[..8]}", SubscriptionId = subscription, Thumbprint = thumbprint, SpaceId = 1, Roles = roles, Environments = environment, AgentVersion = "1.0.0" };

    private Task<TargetEnrollmentTicketUse> RevokeAsync(string ticketId, int spaceId) => Run<ITargetEnrollmentTicketUses, TargetEnrollmentTicketUse>(u => u.RevokeAsync(ticketId, spaceId, 8888, CancellationToken.None));

    private Task AgeTakeAsync(TargetEnrollmentTicketPayload ticket, TimeSpan age) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync("UPDATE target_enrollment_ticket_use SET created_date = now() - {0} WHERE ticket_id = {1}", age, ticket.Id));

    private async Task<(int Id, string Name)> CreateEnvironmentAsync()
    {
        (int, string) created = default;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var environment = await new TestDataBuilder(repository, unitOfWork).CreateEnvironmentAsync($"enroll-{Guid.NewGuid():N}");

            created = (environment.Id, environment.Name);
        });

        return created;
    }
}
