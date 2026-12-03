using System.Linq;
using System.Runtime.ExceptionServices;
using Mediator.Net;
using Mediator.Net.Binding;
using Mediator.Net.Contracts;
using Mediator.Net.Pipeline;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Services.Plans;

namespace Squid.UnitTests.Middlewares;

/// <summary>
/// The dry-run step on a real Mediator.Net pipe, innermost behind a recording step that stands for the unit of work: only the very instance
/// marked stops, before its handler and without any outer AfterExecute (so nothing is saved); every other message, including another of the
/// same type, runs; and a marked message sent from a handler stops without failing the handler that catches it.
/// </summary>
public class DryRunSpecificationTests
{
    private readonly DryRunScope _dryRun = new();
    private readonly List<string> _log = [];

    [Fact]
    public async Task MarkedMessage_StopsBeforeItsHandler_AndNoOuterStepCompletes()
    {
        var mediator = Build();
        var command = new WriteCommand();
        _dryRun.Mark(command);

        var halted = await Should.ThrowAsync<DryRunHaltException>(() => mediator.SendAsync<WriteCommand, WriteResponse>(command));

        halted.MessageType.ShouldBe(typeof(WriteCommand));
        _log.ShouldBe(["outer.before", "outer.exception"]);
    }

    [Fact]
    public async Task UnmarkedMessage_OfTheSameType_RunsItsHandler()
    {
        var mediator = Build();
        _dryRun.Mark(new WriteCommand());

        var response = await mediator.SendAsync<WriteCommand, WriteResponse>(new WriteCommand());

        response.Written.ShouldBeTrue();
        _log.ShouldBe(["outer.before", "handler", "outer.after"]);
    }

    [Fact]
    public async Task MarkedMessageSentFromAHandler_StopsAlone_AndTheSendingHandlerFinishes()
    {
        var mediator = Build();
        PreviewingHandler.DryRun = _dryRun;

        var response = await mediator.SendAsync<PreviewCommand, WriteResponse>(new PreviewCommand());

        response.Written.ShouldBeFalse();
        _log.ShouldBe(["outer.before", "outer.before", "outer.exception", "outer.after"]);
    }

    [Fact]
    public void Unmarking_ReleasesTheInstance()
    {
        var command = new WriteCommand();

        _dryRun.Mark(command);
        _dryRun.Unmark(command);

        _dryRun.IsMarked(command).ShouldBeFalse();
        _dryRun.IsMarked(null).ShouldBeFalse();
    }

    private IMediator Build()
    {
        WriteCommandHandler.Log = _log;

        var builder = new MediatorBuilder();

        builder.RegisterHandlers(new List<MessageBinding> { new(typeof(WriteCommand), typeof(WriteCommandHandler)), new(typeof(PreviewCommand), typeof(PreviewingHandler)) });
        builder.ConfigureGlobalReceivePipe(c =>
        {
            c.AddPipeSpecification(new RecordingStep(_log));
            c.AddPipeSpecification(new DryRunSpecification<IReceiveContext<IMessage>>(_dryRun));
        });

        return builder.Build();
    }

    public sealed class WriteCommand : ICommand
    {
    }

    public sealed class PreviewCommand : ICommand
    {
    }

    public sealed class WriteResponse : IResponse
    {
        public bool Written { get; set; }
    }

    public sealed class WriteCommandHandler : ICommandHandler<WriteCommand, WriteResponse>
    {
        public static List<string> Log { get; set; }

        public Task<WriteResponse> Handle(IReceiveContext<WriteCommand> context, CancellationToken cancellationToken)
        {
            Log.Add("handler");

            return Task.FromResult(new WriteResponse { Written = true });
        }
    }

    public sealed class PreviewingHandler : ICommandHandler<PreviewCommand, WriteResponse>
    {
        public static IDryRunScope DryRun { get; set; }

        public async Task<WriteResponse> Handle(IReceiveContext<PreviewCommand> context, CancellationToken cancellationToken)
        {
            context.TryGetService<IMediator>(out var mediator);

            var command = new WriteCommand();
            DryRun.Mark(command);

            try
            {
                return await mediator.SendAsync<WriteCommand, WriteResponse>(command, cancellationToken);
            }
            catch (DryRunHaltException)
            {
                return new WriteResponse { Written = false };
            }
        }
    }

    private sealed class RecordingStep(List<string> log) : IPipeSpecification<IReceiveContext<IMessage>>
    {
        public bool ShouldExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken) => true;

        public Task BeforeExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken)
        {
            log.Add("outer.before");

            return Task.CompletedTask;
        }

        public Task Execute(IReceiveContext<IMessage> context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AfterExecute(IReceiveContext<IMessage> context, CancellationToken cancellationToken)
        {
            log.Add("outer.after");

            return Task.CompletedTask;
        }

        public Task OnException(Exception ex, IReceiveContext<IMessage> context)
        {
            log.Add("outer.exception");

            ExceptionDispatchInfo.Capture(ex).Throw();

            return Task.CompletedTask;
        }
    }
}
