using System.Net;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Idempotency;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Idempotency;
using Squid.Message.Response;

namespace Squid.UnitTests.Middlewares;

public class IdempotencySpecificationTests
{
    private readonly HttpAgentCallContext _callContext = new();
    private readonly Mock<IIdempotencyService> _service = new();
    private readonly IdempotencySpecification<IReceiveContext<IMessage>> _step;

    public IdempotencySpecificationTests()
    {
        _step = new IdempotencySpecification<IReceiveContext<IMessage>>(_callContext, _service.Object);
    }

    [Fact]
    public async Task SubmittedCommand_ReservesTheKey_AndCompletesTheTicketWithItsResponse()
    {
        var ticket = new IdempotencyTicket(7);
        var context = Context(new TestCommand());
        var response = new object();
        _service.Setup(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>())).ReturnsAsync(ticket);

        await _step.BeforeExecute(context, CancellationToken.None);
        context.Result = response;
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.CompleteAsync(ticket, response, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SubmittedCommandWithoutATicket_CompletesNothing()
    {
        var context = Context(new TestCommand());

        await _step.BeforeExecute(context, CancellationToken.None);
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>()), Times.Once);
        _service.Verify(s => s.CompleteAsync(It.IsAny<IdempotencyTicket>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CommandSentFromInsideAHandler_NeverTouchesTheKey()
    {
        var outer = Context(new TestRequest());
        var nested = Context(new TestCommand());

        await _step.BeforeExecute(outer, CancellationToken.None);
        await _step.BeforeExecute(nested, CancellationToken.None);
        await _step.AfterExecute(nested, CancellationToken.None);
        await _step.AfterExecute(outer, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CommandMarkedForADryRun_NeverReservesTheKey_EvenWhenSubmitted()
    {
        var dryRun = new DryRunScope();
        var step = new IdempotencySpecification<IReceiveContext<IMessage>>(_callContext, _service.Object, dryRun);
        var context = Context(new TestCommand());
        dryRun.Mark(context.Message);

        await step.BeforeExecute(context, CancellationToken.None);
        await step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
        _callContext.Enter(new TestCommand()).ShouldBeTrue("the dry-run command was entered and exited like any other");
    }

    [Fact]
    public async Task Request_NeverTouchesTheKey()
    {
        var context = Context(new TestRequest());

        await _step.BeforeExecute(context, CancellationToken.None);
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CommandWithNoIdempotencyAttribute_NeverTouchesTheKey()
    {
        var context = Context(new ConfirmSelfMfaEnrollmentCommand { Code = "123456" });

        await _step.BeforeExecute(context, CancellationToken.None);
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
        _service.Verify(s => s.CompleteAsync(It.IsAny<IdempotencyTicket>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SecondCommandAfterTheFirstFinished_IsSubmittedToo()
    {
        var first = Context(new TestCommand());
        var second = Context(new TestCommand());

        await _step.BeforeExecute(first, CancellationToken.None);
        await _step.AfterExecute(first, CancellationToken.None);
        await _step.BeforeExecute(second, CancellationToken.None);

        _service.Verify(s => s.BeginAsync(second.Message, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FailedCommand_GivesItsKeyBack_AndTheFailureStillReachesTheCaller()
    {
        var ticket = new IdempotencyTicket(9);
        var context = Context(new TestCommand());
        _service.Setup(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>())).ReturnsAsync(ticket);

        await _step.BeforeExecute(context, CancellationToken.None);

        await Should.ThrowAsync<InvalidOperationException>(() => _step.OnException(new InvalidOperationException("handler failed"), context));

        _service.Verify(s => s.AbandonAsync(ticket), Times.Once);
        _callContext.Enter(new TestCommand()).ShouldBeTrue("the failed command is no longer in flight");
    }

    [Fact]
    public async Task Replay_AnswersTheStoredResponse_WithoutRethrowing_AndAbandonsNothing()
    {
        var stored = new object();
        var context = Context(new TestCommand());
        _service.Setup(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>())).ThrowsAsync(new IdempotentReplayException(stored));

        var thrown = await Should.ThrowAsync<IdempotentReplayException>(() => _step.BeforeExecute(context, CancellationToken.None));
        var answer = _step.OnException(thrown, context);

        (await (Task<object>)answer).ShouldBeSameAs(stored);
        context.Result.ShouldBeSameAs(stored);
        _service.Verify(s => s.AbandonAsync(It.IsAny<IdempotencyTicket>()), Times.Never);
    }

    [Fact]
    public async Task RunbookDispatchFailure_AbandonsTicket_AndDoesNotPoisonCache()
    {
        var ticket = new IdempotencyTicket(11);
        var context = Context(new RunRunbookCommand());
        var response = new RunRunbookResponse
        {
            Code = HttpStatusCode.ServiceUnavailable,
            Msg = "Runbook execution could not be dispatched to the background queue.",
            Data = new RunbookRunDto { Id = 42 }
        };
        _service.Setup(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>())).ReturnsAsync(ticket);

        await _step.BeforeExecute(context, CancellationToken.None);
        context.Result = response;
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.AbandonAsync(ticket), Times.Once);
        _service.Verify(s => s.CompleteAsync(It.IsAny<IdempotencyTicket>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
        context.Result.ShouldBeSameAs(response);
        _callContext.Enter(new TestCommand()).ShouldBeTrue("the command exited cleanly so retries can proceed");
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OrdinaryCommandReturningSquidResponse_StillCompletesTicket(HttpStatusCode status)
    {
        var ticket = new IdempotencyTicket(12);
        var context = Context(new TestCommand());
        var response = new SquidResponse { Code = status };
        _service.Setup(s => s.BeginAsync(context.Message, It.IsAny<CancellationToken>())).ReturnsAsync(ticket);

        await _step.BeforeExecute(context, CancellationToken.None);
        context.Result = response;
        await _step.AfterExecute(context, CancellationToken.None);

        _service.Verify(s => s.CompleteAsync(ticket, response, It.IsAny<CancellationToken>()), Times.Once);
        _service.Verify(s => s.AbandonAsync(It.IsAny<IdempotencyTicket>()), Times.Never);
    }

    private static IReceiveContext<IMessage> Context(IMessage message) => new ReceiveContext<IMessage>(message);

    private sealed class TestCommand : ICommand
    {
    }

    private sealed class TestRequest : IRequest
    {
    }
}
