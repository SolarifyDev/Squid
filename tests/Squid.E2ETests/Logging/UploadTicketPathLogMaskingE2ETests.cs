using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using Squid.Api;
using Squid.Api.Logging;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Constants;
using Xunit;

namespace Squid.E2ETests.Logging;

/// <summary>
/// High fidelity for the logging seam: a real ASP.NET Core host on a TestServer logging through the production logger configuration
/// (<c>Program.BaseLoggerConfiguration</c>) into a capturing sink, with ASP.NET Core's own hosting log and Serilog's request log, as the API
/// host has them. A request to a package upload URL or to the upload page is logged with its path, but never with the ticket in it; other paths
/// are untouched.
/// </summary>
[Trait("Category", "E2E")]
public class UploadTicketPathLogMaskingE2ETests
{
    private const string Ticket = "squ1.eyJ0aWNrZXQiOiJ0ZXN0In0.c2lnbmF0dXJlLWluLXRoZS11cmw";

    [Fact]
    public async Task AnUploadRequest_IsLogged_WithTheTicketMasked_ByTheHostingAndTheRequestLog()
    {
        var events = await LogOfRequestAsync($"{PackageUploadUrls.Path}/{Ticket}");
        var rendered = events.Select(e => e.RenderMessage()).ToList();

        rendered.ShouldContain(m => m.Contains("Request starting") && m.Contains($"{PackageUploadUrls.Path}/{SensitivePathEnricher.Mask}"), "ASP.NET Core's hosting log still names the route");
        rendered.ShouldContain(m => m.Contains("responded") && m.Contains($"{PackageUploadUrls.Path}/{SensitivePathEnricher.Mask}"), "Serilog's request log still names the route");
        rendered.Where(m => m.Contains("c2lnbmF0dXJlLWluLXRoZS11cmw")).ShouldBeEmpty("no rendered log line holds the ticket");
        events.SelectMany(e => e.Properties.Values).Select(v => v.ToString()).Where(v => v.Contains("c2lnbmF0dXJlLWluLXRoZS11cmw")).ShouldBeEmpty("no log property holds the ticket");
    }

    // The bundled UI serves the upload page at /uploads/{ticket}; its request is logged like any other, without the ticket.
    [Fact]
    public async Task AnUploadPageRequest_IsLogged_WithTheTicketMasked()
    {
        var events = await LogOfRequestAsync(PackageUploadPages.PagePath(Ticket));
        var rendered = events.Select(e => e.RenderMessage()).ToList();

        rendered.ShouldContain(m => m.Contains("responded") && m.Contains($"{PackageUploadPages.Prefix}{SensitivePathEnricher.Mask}"), "Serilog's request log still names the page");
        rendered.Where(m => m.Contains("c2lnbmF0dXJlLWluLXRoZS11cmw")).ShouldBeEmpty("no rendered log line holds the ticket");
        events.SelectMany(e => e.Properties.Values).Select(v => v.ToString()).Where(v => v.Contains("c2lnbmF0dXJlLWluLXRoZS11cmw")).ShouldBeEmpty("no log property holds the ticket");
    }

    [Fact]
    public async Task AnyOtherRequest_IsLoggedAsItWas()
    {
        var events = await LogOfRequestAsync("/api/v2/packages/Acme.Web/versions");

        events.Select(e => e.RenderMessage()).ShouldContain(m => m.Contains("responded") && m.Contains("/api/v2/packages/Acme.Web/versions"));
    }

    private static async Task<List<LogEvent>> LogOfRequestAsync(string path)
    {
        var sink = new ListSink();
        await using var logger = Program.BaseLoggerConfiguration("Squid.Api").MinimumLevel.Information().WriteTo.Sink(sink).CreateLogger();

        var builder = WebApplication.CreateBuilder();

        builder.WebHost.UseTestServer();
        builder.Host.UseSerilog(logger);

        await using var app = builder.Build();

        app.UseSerilogRequestLogging(o => o.Logger = logger);
        app.MapPost("/{**path}", () => Results.Ok());

        await app.StartAsync();

        using var client = app.GetTestClient();

        (await client.PostAsync(path, new ByteArrayContent([1, 2, 3]))).EnsureSuccessStatusCode();

        await app.StopAsync();

        return sink.Events.ToList();
    }

    private sealed class ListSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public IReadOnlyList<LogEvent> Events { get { lock (_events) return _events.ToList(); } }

        public void Emit(LogEvent logEvent) { lock (_events) _events.Add(logEvent); }
    }
}
