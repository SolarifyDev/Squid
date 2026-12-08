using System.Linq;
using System.Runtime.ExceptionServices;
using Mediator.Net;
using Mediator.Net.Binding;
using Mediator.Net.Contracts;
using Mediator.Net.Pipeline;

namespace Squid.UnitTests.Middlewares;

/// <summary>
/// Pins the Mediator.Net 4.9 behaviour the idempotency step (and every later global-pipe step) is built on, against a real
/// <see cref="MediatorBuilder"/> pipe: steps wrap in the order they are added (the first added is outermost), an exception thrown before the
/// handler skips the handler and every outer step's AfterExecute (so the unit of work never saves), an inner step that answers an exception
/// without rethrowing hands its <see cref="IContext{TMessage}.Result"/> to the caller while the outer steps finish normally, and a message sent
/// from inside a handler runs through the same pipe again.
/// </summary>
public class MediatorPipelineBehaviourTests
{
    [Fact]
    public async Task Steps_WrapInTheOrderTheyAreAdded_FirstAddedIsOutermost()
    {
        var log = new List<string>();
        var mediator = Build(log, new RecordingStep("outer", log), new RecordingStep("inner", log));

        await mediator.SendAsync<PingCommand, PingResponse>(new PingCommand());

        log.ShouldBe(["outer.before", "inner.before", "handler", "inner.after", "outer.after"]);
    }

    [Fact]
    public async Task ThrowingBeforeTheHandler_SkipsTheHandler_AndEveryOuterAfterExecute()
    {
        var log = new List<string>();
        var mediator = Build(log, new RecordingStep("outer", log), new RecordingStep("inner", log) { ThrowBefore = true });

        await Should.ThrowAsync<StepFailedException>(() => mediator.SendAsync<PingCommand, PingResponse>(new PingCommand()));

        log.ShouldBe(["outer.before", "inner.before", "inner.exception", "outer.exception"]);
    }

    [Fact]
    public async Task InnerStepAnsweringItsOwnException_HandsItsResultToTheCaller_AndOuterStepsFinishNormally()
    {
        var log = new List<string>();
        var answer = new PingResponse { Text = "stored" };
        var mediator = Build(log, new RecordingStep("outer", log), new RecordingStep("inner", log) { ThrowBefore = true, AnswerWith = answer });

        var response = await mediator.SendAsync<PingCommand, PingResponse>(new PingCommand());

        response.ShouldBeSameAs(answer);
        log.ShouldBe(["outer.before", "inner.before", "inner.exception", "outer.after"]);
    }

    // Without a context result, Mediator.Net answers with the result of the task OnException returned: a task of null answers null.
    [Fact]
    public async Task InnerStepAnsweringWithANullResultTask_GivesTheCallerNull()
    {
        var mediator = Build(new List<string>(), new RecordingStep("inner", new List<string>()) { ThrowBefore = true, Answers = true });

        var response = await mediator.SendAsync<PingCommand, PingResponse>(new PingCommand());

        response.ShouldBeNull();
    }

    // ...while Task.CompletedTask (like an async method's task) carries a VoidTaskResult, which the caller then fails to cast.
    [Fact]
    public async Task InnerStepAnsweringWithTaskCompletedTask_AndNoResult_FailsTheCaller()
    {
        var mediator = Build(new List<string>(), new RecordingStep("inner", new List<string>()) { ThrowBefore = true, Answers = true, AnswerWithCompletedTask = true });

        await Should.ThrowAsync<InvalidCastException>(() => mediator.SendAsync<PingCommand, PingResponse>(new PingCommand()));
    }

    [Fact]
    public async Task MessageSentFromAHandler_RunsThroughTheSamePipe_WhileTheOuterOneIsInFlight()
    {
        var log = new List<string>();
        var mediator = Build(log, new RecordingStep("step", log));

        await mediator.SendAsync<OuterCommand, PingResponse>(new OuterCommand());

        log.ShouldBe(["step.before", "step.before", "handler", "step.after", "step.after"]);
    }

    // The dry run relies on this: a failure of a message sent from a handler reaches only that handler, which may catch it and answer normally.
    [Fact]
    public async Task FailureOfAMessageSentFromAHandler_CaughtByThatHandler_LetsTheOuterPipeFinishNormally()
    {
        var log = new List<string>();
        var mediator = Build(log, new RecordingStep("step", log) { ThrowBeforeOn = typeof(PingCommand) });

        var response = await mediator.SendAsync<CatchingOuterCommand, PingResponse>(new CatchingOuterCommand());

        response.Text.ShouldBe("caught");
        log.ShouldBe(["step.before", "step.before", "step.exception", "step.after"]);
    }

    private static IMediator Build(List<string> log, params RecordingStep[] steps)
    {
        PingCommandHandler.Log = log;

        var builder = new MediatorBuilder();

        builder.RegisterHandlers(new List<MessageBinding> { new(typeof(PingCommand), typeof(PingCommandHandler)), new(typeof(OuterCommand), typeof(OuterCommandHandler)), new(typeof(CatchingOuterCommand), typeof(CatchingOuterCommandHandler)) });
        builder.ConfigureGlobalReceivePipe(c => { foreach (var step in steps) c.AddPipeSpecification(step); });

        return builder.Build();
    }

    public sealed class PingCommand : ICommand
    {
    }

    public sealed class OuterCommand : ICommand
    {
    }

    public sealed class PingResponse : IResponse
    {
        public string Text { get; set; }
    }

    public sealed class PingCommandHandler : ICommandHandler<PingCommand, PingResponse>
    {
        public static List<string> Log { get; set; }

        public Task<PingResponse> Handle(IReceiveContext<PingCommand> context, CancellationToken cancellationToken)
        {
            Log.Add("handler");

            return Task.FromResult(new PingResponse { Text = "handled" });
        }
    }

    public sealed class OuterCommandHandler : ICommandHandler<OuterCommand, PingResponse>
    {
        public async Task<PingResponse> Handle(IReceiveContext<OuterCommand> context, CancellationToken cancellationToken)
        {
            context.TryGetService<IMediator>(out var mediator);

            return await mediator.SendAsync<PingCommand, PingResponse>(new PingCommand(), cancellationToken);
        }
    }

    public sealed class CatchingOuterCommand : ICommand
    {
    }

    public sealed class CatchingOuterCommandHandler : ICommandHandler<CatchingOuterCommand, PingResponse>
    {
        public async Task<PingResponse> Handle(IReceiveContext<CatchingOuterCommand> context, CancellationToken cancellationToken)
        {
            context.TryGetService<IMediator>(out var mediator);

            try
            {
                return await mediator.SendAsync<PingCommand, PingResponse>(new PingCommand(), cancellationToken);
            }
            catch (StepFailedException)
            {
                return new PingResponse { Text = "caught" };
            }
        }
    }

    private sealed class StepFailedException() : Exception("step failed");

    private sealed class RecordingStep(string name, List<string> log) : IPipeSpecification<IReceiveContext<IMessage>>
    {
        public bool ThrowBefore { get; init; }

        public Type ThrowBeforeOn { get; init; }

        public PingResponse AnswerWith { get; init; }

        public bool Answers { get; init; }

        public bool AnswerWithCompletedTask { get; init; }

        public bool ShouldExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken) => true;

        public Task BeforeExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken)
        {
            log.Add($"{name}.before");

            if (ThrowBefore || ThrowBeforeOn?.IsInstanceOfType(context.Message) == true) throw new StepFailedException();

            return Task.CompletedTask;
        }

        public Task Execute(IReceiveContext<IMessage> context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AfterExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken)
        {
            log.Add($"{name}.after");

            return Task.CompletedTask;
        }

        public Task OnException(Exception ex, IReceiveContext<IMessage> context)
        {
            log.Add($"{name}.exception");

            if (AnswerWith == null && !Answers) ExceptionDispatchInfo.Capture(ex).Throw();

            context.Result = AnswerWith;

            return AnswerWithCompletedTask ? Task.CompletedTask : Task.FromResult<object>(AnswerWith);
        }
    }
}
