using System.Collections.Concurrent;
using System.Linq;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Api.Mcp;
using Squid.Core.Services.Deployments.Channels.Exceptions;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Mcp;

/// <summary>What an agent is refused is a warning in the server's log, and only a fault of the server is an error.</summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public class McpFailureLogTests
{
    [Theory]
    [InlineData(true, LogEventLevel.Warning)]
    [InlineData(false, LogEventLevel.Error)]
    public async Task ARefusalIsAWarning_AFaultIsAnError(bool refused, LogEventLevel expected)
    {
        var host = new McpTestHost();
        var events = new ConcurrentQueue<LogEvent>();
        var original = Log.Logger;

        host.Mediator.OnSend = _ => throw (refused ? new ChannelNotFoundException(4711) : new InvalidOperationException("broken 4711"));

        try
        {
            Log.Logger = new LoggerConfiguration().WriteTo.Sink(new Sink(events)).CreateLogger();

            (await host.CallAsync(McpTools.ListEnvironments)).IsError.ShouldBe(true);
        }
        finally
        {
            Log.Logger = original;
        }

        events.Single().Level.ShouldBe(expected);
    }

    // Log.Logger is process-wide and other tests log in parallel, so only this test's failures are kept.
    private sealed class Sink(ConcurrentQueue<LogEvent> events) : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith("MCP tool") && (logEvent.Exception?.Message ?? logEvent.RenderMessage()).Contains("4711")) events.Enqueue(logEvent);
        }
    }
}
