using System.Linq;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.TargetEnrollment;
using Squid.Core.Services.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Account;

namespace Squid.UnitTests.Services.Machines.Enrollment;

/// <summary>Who a ticket acts as: its creator until it enrolls its target, then its own standing, whatever became of the creator.</summary>
public class TargetEnrollmentTicketAuthenticatorTests
{
    private readonly TargetEnrollmentTicketCodec _codec = TargetEnrollmentTicketCodecTests.Codec("unit-test-jwt-key");
    private readonly Mock<ITargetEnrollmentTicketUses> _uses = new();
    private readonly Mock<IAccountService> _accounts = new();

    [Fact]
    public async Task AnUnusedTicket_ActsAsItsCreator()
    {
        _accounts.Setup(a => a.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new UserAccountDto { Id = 7, UserName = "owner" });

        var caller = await AuthenticateAsync();

        (caller.UserId, caller.UserName, caller.ActsAsTicket).ShouldBe((7, "owner", false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnusedTicket_OfADisabledOrDeletedCreator_IsInvalid(bool exists)
    {
        _accounts.Setup(a => a.GetByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(exists ? new UserAccountDto { Id = 7, IsDisabled = true } : null);

        await Should.ThrowAsync<TargetEnrollmentTicketInvalidException>(AuthenticateAsync);
    }

    [Theory]
    [InlineData(42, false)]
    [InlineData(null, true)]
    public async Task ATicketThatEnrolledItsTarget_OrWasRevoked_ActsWithItsOwnStanding_WithoutAskingForItsCreator(int? machineId, bool revoked)
    {
        _uses.Setup(u => u.FindAsync("t-1", It.IsAny<CancellationToken>())).ReturnsAsync(new TargetEnrollmentTicketUse(machineId, revoked ? DateTimeOffset.UtcNow : null));

        var caller = await AuthenticateAsync();

        (caller.UserId, caller.ActsAsTicket).ShouldBe((CurrentUsers.InternalUser.Id, true));
        _accounts.Verify(a => a.GetByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ATicketThisServerDidNotSign_IsInvalid() => await Should.ThrowAsync<TargetEnrollmentTicketInvalidException>(() => new TargetEnrollmentTicketAuthenticator(_codec, _uses.Object, _accounts.Object).AuthenticateAsync("sqe1.a.b", CancellationToken.None));

    // Only the submitted registration's failure gives its ticket back.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task TheSpecification_GivesTheTicketBack_OnlyWhenTheSubmittedMessageFails(bool submitted, int abandons)
    {
        var callContext = new Mock<IAgentCallContext>();
        var gate = new Mock<ITargetEnrollmentGate>();
        var message = new Squid.Message.Commands.Machine.RegisterTentaclePollingCommand();

        callContext.Setup(c => c.IsSubmitted(message)).Returns(submitted);

        await Should.ThrowAsync<InvalidOperationException>(() => new TargetEnrollmentSpecification<IReceiveContext<IMessage>>(callContext.Object, gate.Object).OnException(new InvalidOperationException("boom"), new ReceiveContext<IMessage>(message)));

        gate.Verify(g => g.AbandonAsync(), Times.Exactly(abandons));
    }

    private Task<Squid.Message.Models.Machines.TargetEnrollmentTicketCaller> AuthenticateAsync() => new TargetEnrollmentTicketAuthenticator(_codec, _uses.Object, _accounts.Object).AuthenticateAsync(_codec.Issue(TargetEnrollmentTicketCodecTests.Payload()), CancellationToken.None);
}
