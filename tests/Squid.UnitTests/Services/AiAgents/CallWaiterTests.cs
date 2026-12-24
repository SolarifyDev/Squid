using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Models.Events;
using Squid.UnitTests.Services.LiveEvents;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>What every wait for long work gets, whatever the work: its own words cannot be trusted to be clean, because they carry what other programs print.</summary>
public class CallWaiterTests
{
    [Fact]
    public async Task WhatACallerIsTold_IsOneCleanLine_WhateverTheWorkSays()
    {
        var progress = new CallProgress();
        var told = new List<string>();
        progress.Listen((message, _) =>
        {
            told.Add(message);

            return Task.CompletedTask;
        });
        var provenance = new Mock<IRequestProvenanceAccessor>();
        provenance.Setup(p => p.Current).Returns(RequestProvenance.Server);
        var waiter = new CallWaiter(new LiveSignal(new FakeLiveRelay()), new LiveEventSetting(), progress, provenance.Object, new Mock<IAssistantRunAccessor>().Object);

        await waiter.WaitAsync(new CallWait<string>(new LiveTopic("work", "1"), _ => Task.FromResult("busy"), _ => false) { HasBegun = _ => true, Describe = _ => "one\u202e\u001b[31m\ntwo", Asked = TimeSpan.FromMilliseconds(50), InServer = TimeSpan.FromMinutes(1) }, CancellationToken.None);

        var line = told.ShouldHaveSingleItem();
        line.ShouldStartWith("one");
        line.ShouldNotContain('\u202e');
        line.ShouldNotContain('\u001b');
        line.ShouldNotContain('\n');
    }
}
