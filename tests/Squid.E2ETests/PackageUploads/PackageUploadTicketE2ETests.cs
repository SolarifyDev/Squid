using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Shouldly;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.BuiltInPackages;
using Xunit;

namespace Squid.E2ETests.PackageUploads;

/// <summary>
/// High fidelity: one-time package upload tickets end to end on the production API host on real Kestrel (free loopback port) over a real,
/// isolated Postgres database and a real FileSystem package store. An AI-agent key gets a ticket through the built-in MCP endpoint (official
/// ModelContextProtocol C# client), then the file goes to the returned URL over plain HTTP with no API key (and once through the returned curl
/// command itself, when curl is installed), and once as a browser on the returned upload page sends it: the version is stored by the real push ingestion and its event names the agent's key and entry.
/// The wrong digest, the wrong size, a reused, expired or tampered ticket, one for another package or space, and one whose key was revoked are
/// refused with their error kinds and store nothing; the ticket authenticates no other route and the upload route takes no other credential;
/// REST issuance keeps the gate's Low rule (Idempotency-Key) and a ReadOnly space refuses it.
/// </summary>
[Trait("Category", "McpE2E")]
public class PackageUploadTicketE2ETests : IClassFixture<KestrelApiHostE2EFixture<PackageUploadTicketE2ETests>>, IClassFixture<BuiltInPackageCanonicalRoutesE2ETests.StoreRoot>, IAsyncLifetime
{
    private const string CurrentProtocol = "2026-07-28";
    private const string Policy = "/api/v2/spaces/agent-policy";
    private const int DocumentCreatedCategory = 1;

    private readonly KestrelApiHostE2EFixture<PackageUploadTicketE2ETests> _fixture;
    private readonly BuiltInPackageCanonicalRoutesE2ETests.StoreRoot _store;
    private readonly HttpClient _anonymous;

    private RoutingCaller _owner;
    private string _agentKey;

    public PackageUploadTicketE2ETests(KestrelApiHostE2EFixture<PackageUploadTicketE2ETests> fixture, BuiltInPackageCanonicalRoutesE2ETests.StoreRoot store)
    {
        _fixture = fixture;
        _store = store;
        _anonymous = new HttpClient();
    }

    public async Task InitializeAsync()
    {
        if (!_store.Configured) await PackageFiles.UseSeededStoreAtAsync(_fixture, _store.Path);

        _store.Configured = true;
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _agentKey = await CreateAgentKeyAsync(_owner.Jwt);
    }

    public Task DisposeAsync()
    {
        _anonymous.Dispose();

        return Task.CompletedTask;
    }

    // ── The happy path ──────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgent_GetsATicketOverMcp_AndAPlainHttpUploadWithIt_StoresTheVersion_AsTheAgent()
    {
        var packageId = Unique("Acme.Mcp");
        var file = PackageFiles.Zip(packageId);

        var ticket = await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file);
        var uploaded = await UploadAsync(ticket["uploadUrl"]!.GetValue<string>(), file);

        uploaded.Status.ShouldBe(HttpStatusCode.OK, uploaded.Raw);
        uploaded.Body!["data"]!["package"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");
        uploaded.Body!["data"]!["package"]!["sha256"]!.GetValue<string>().ShouldBe(Sha(file));
        ticket["method"]!.GetValue<string>().ShouldBe("POST");
        DateTimeOffset.Parse(ticket["expiresAt"]!.GetValue<string>()).ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(9), DateTimeOffset.UtcNow.AddMinutes(10).AddSeconds(5));
        ticket["uploadUrl"]!.GetValue<string>().ShouldStartWith($"{_fixture.BaseAddress.ToString().TrimEnd('/')}{PackageUploadUrls.Path}/squ1.");

        var read = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/packages/{packageId}/versions/1.0.0");

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        (await ScalarAsync($"SELECT count(*)::text FROM event e JOIN user_account_api_key k ON k.id = e.api_key_id AND k.user_account_id = e.user_id WHERE e.category = {DocumentCreatedCategory} AND e.origin = {(int)CallerOrigin.Mcp} AND e.established_with = 2 AND k.kind = {(int)ApiKeyKind.AiAgent} AND e.references_json->>'Name' LIKE '{packageId} 1.0.0 (uploaded with a one-time ticket%'")).ShouldBe("1", "the event names the agent's key, its user and the MCP entry");
        (await ScalarAsync($"SELECT count(*)::text FROM builtin_package p JOIN user_account_api_key k ON k.user_account_id = p.published_by WHERE p.package_id = '{packageId}' AND k.kind = {(int)ApiKeyKind.AiAgent}")).ShouldBe("1", "published by the ticket's caller");
    }

    // A harness without a shell: the person opens pageUrl (served by the bundled UI without a sign-in, despite the dots in the ticket) and the
    // page sends the file as a browser does, from Squid's own origin with the file's own content type and no credential but the ticket.
    [Fact]
    public async Task WithoutAShell_ThePersonOpensThePageUrl_AndABrowserUploadFromIt_StoresTheVersion()
    {
        var packageId = Unique("Acme.Page");
        var file = PackageFiles.Zip(packageId);
        var origin = _fixture.BaseAddress.ToString().TrimEnd('/');

        var result = await CallPrepareOverMcpAsync(_agentKey, packageId, "2.0.0", file);
        var ticket = Structured(result)["data"]!;
        var pageUrl = ticket["pageUrl"]!.GetValue<string>();
        var uploadUrl = ticket["uploadUrl"]!.GetValue<string>();

        pageUrl.ShouldBe($"{origin}{PackageUploadPages.Prefix}{TicketOf(uploadUrl)}", "a request from this machine gets a full link on its own origin, for the same ticket");
        ticket["warning"].ShouldBeNull();
        Structured(result)["nextStep"]!.GetValue<string>().ShouldContain($"ask the user to open {pageUrl} and choose the file");

        using var page = new HttpRequestMessage(HttpMethod.Get, pageUrl);
        page.Headers.Accept.ParseAdd("text/html");
        using var pageResponse = await _anonymous.SendAsync(page);

        pageResponse.StatusCode.ShouldBe(HttpStatusCode.OK, "the bundled UI serves the upload page to a browser that is not signed in");
        (await pageResponse.Content.ReadAsStringAsync()).ShouldContain(ApiHostE2EFixture<PackageUploadTicketE2ETests>.SpaIndexMarker);

        using var upload = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = new ByteArrayContent(file) };
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        upload.Headers.TryAddWithoutValidation("Origin", origin);
        upload.Headers.Referrer = new Uri(pageUrl);
        upload.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        upload.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        using var uploaded = await _anonymous.SendAsync(upload);
        var raw = await uploaded.Content.ReadAsStringAsync();

        uploaded.StatusCode.ShouldBe(HttpStatusCode.OK, raw);
        JsonNode.Parse(raw)!["data"]!["package"]!["version"]!.GetValue<string>().ShouldBe("2.0.0", raw);
        (await VersionsAsync(packageId)).ShouldBe("1");
    }

    // The returned command as an agent's shell runs it: the file streamed from a path with a space; a refused file prints the error envelope and fails.
    [Fact]
    public async Task TheReturnedCurlCommand_UploadsTheFile_AndShowsTheErrorOfARefusedOne()
    {
        if (!CurlIsInstalled()) return;

        var packageId = Unique("Acme.Curl");
        var file = PackageFiles.Zip(packageId);
        var folder = Path.Combine(Path.GetTempPath(), $"squid e2e curl {Guid.NewGuid():N}");
        var path = Path.Combine(folder, $"{packageId} build.zip");
        var wrong = Path.Combine(folder, "wrong file.zip");

        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(path, file);
        await File.WriteAllBytesAsync(wrong, [.. file[..^1], (byte)(file[^1] ^ 0xFF)]);

        try
        {
            var refusedTicket = await PrepareOverMcpAsync(_agentKey, packageId, "3.1.4", file, idempotencyKey: Guid.NewGuid().ToString("N"));
            var (refusedExit, refusedOutput) = await RunShellAsync(refusedTicket["curl"]!.GetValue<string>().Replace(PackageUploadUrls.FilePlaceholder, wrong));

            refusedExit.ShouldBe(22, refusedOutput);
            refusedOutput.ShouldContain("UploadDigestMismatch", Case.Sensitive, "--fail-with-body shows the error envelope");

            var (exitCode, output) = await RunShellAsync(refusedTicket["curl"]!.GetValue<string>().Replace(PackageUploadUrls.FilePlaceholder, path));

            exitCode.ShouldBe(0, output);
            JsonNode.Parse(output)!["data"]!["package"]!["version"]!.GetValue<string>().ShouldBe("3.1.4", output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task AFileLargerThanKestrelsDefaultLimit_StreamsThroughTheTicketRoute()
    {
        var packageId = Unique("Acme.Large");
        var file = LargeZip(31_000_000);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();

        var uploaded = await UploadAsync(url, file);

        uploaded.Status.ShouldBe(HttpStatusCode.OK, uploaded.Raw);
        uploaded.Body!["data"]!["package"]!["sizeBytes"]!.GetValue<long>().ShouldBe(file.LongLength);
    }

    [Fact]
    public async Task TheSameArguments_AnswerTheSameUrl_WhileItLives()
    {
        var packageId = Unique("Acme.Replay");
        var file = PackageFiles.Zip(packageId);

        var slot = SlotNow();
        var first = await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file);
        var again = await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file);

        if (SlotNow() != slot) return; // the calls straddled a slot boundary: a new key there is the design

        again["uploadUrl"]!.GetValue<string>().ShouldBe(first["uploadUrl"]!.GetValue<string>(), "a retry replays the answer (the key carries the ticket's lifetime slot, so it is still alive)");
    }

    // ── Refusals ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheWrongDigest_IsRefused400_StoresNothing_AndTheSameTicketThenTakesTheRightFile()
    {
        var packageId = Unique("Acme.Digest");
        var file = PackageFiles.Zip(packageId);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();
        var other = (byte[])file.Clone();

        other[^1] ^= 0xFF;

        var refused = await UploadAsync(url, other);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadDigestMismatch");
        (await VersionsAsync(packageId)).ShouldBe("0");

        (await UploadAsync(url, file)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task TheWrongSize_IsRefused400_AndStoresNothing(int extraBytes)
    {
        var packageId = Unique("Acme.Size");
        var file = PackageFiles.Zip(packageId);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();
        var body = extraBytes > 0 ? [.. file, 0] : file[..^1];

        var refused = await UploadAsync(url, body);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadSizeMismatch");
        (await VersionsAsync(packageId)).ShouldBe("0");
    }

    [Fact]
    public async Task AUsedTicket_IsRefused409()
    {
        var packageId = Unique("Acme.Reuse");
        var file = PackageFiles.Zip(packageId);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();

        (await UploadAsync(url, file)).Status.ShouldBe(HttpStatusCode.OK);

        var again = await UploadAsync(url, file);

        again.Status.ShouldBe(HttpStatusCode.Conflict, again.Raw);
        again.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadTicketUsed");
    }

    // Signed by the server itself, but its lifetime is over.
    [Fact]
    public async Task AnExpiredTicket_IsRefused410()
    {
        var packageId = Unique("Acme.Expired");
        var file = PackageFiles.Zip(packageId);
        var payload = await PayloadOfAsync(await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file));
        var expired = Issue(new PackageUploadTicketPayload { Id = Guid.NewGuid().ToString("N"), UserId = payload.UserId, ApiKeyId = payload.ApiKeyId, Origin = payload.Origin, SpaceId = 1, PackageId = packageId, PackageVersion = "1.0.0", SizeBytes = file.Length, Sha256 = Sha(file), ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeSeconds() });

        var refused = await UploadAsync(UrlFor(expired), file);

        refused.Status.ShouldBe(HttpStatusCode.Gone, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadTicketExpired");
        (await VersionsAsync(packageId)).ShouldBe("0");
    }

    // The package, version and space are inside the signed ticket, never in the URL: changing any of them breaks the signature.
    [Theory]
    [InlineData("pkg")]
    [InlineData("ver")]
    [InlineData("sp")]
    [InlineData("signature")]
    public async Task ATamperedTicket_ForAnotherPackageVersionOrSpace_IsRefused401(string field)
    {
        var packageId = Unique("Acme.Tamper");
        var file = PackageFiles.Zip(packageId);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();
        var tampered = field switch
        {
            "pkg" => Rewrite(url, $"\"pkg\":\"{packageId}\"", "\"pkg\":\"Acme.Other\""),
            "ver" => Rewrite(url, "\"ver\":\"1.0.0\"", "\"ver\":\"9.9.9\""),
            "sp" => Rewrite(url, "\"sp\":1", "\"sp\":2"),
            _ => url[..^4] + "AAAA"
        };

        var refused = await UploadAsync(tampered, file);

        refused.Status.ShouldBe(HttpStatusCode.Unauthorized, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadTicketInvalid");
        (await ScalarAsync($"SELECT count(*)::text FROM builtin_package WHERE package_id IN ('{packageId}', 'Acme.Other')")).ShouldBe("0");
    }

    // A ticket the server signed for a space its caller is no member of: the upload re-authorizes the caller there, and is refused.
    [Fact]
    public async Task ATicketForASpaceTheCallerIsNotIn_IsRefused_AndStoresNothing()
    {
        var packageId = Unique("Acme.Space");
        var file = PackageFiles.Zip(packageId);
        var payload = await PayloadOfAsync(await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file));
        var otherSpace = Issue(new PackageUploadTicketPayload { Id = Guid.NewGuid().ToString("N"), UserId = payload.UserId, ApiKeyId = payload.ApiKeyId, SpaceId = 4242, PackageId = packageId, SizeBytes = file.Length, Sha256 = Sha(file), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() });

        var refused = await UploadAsync(UrlFor(otherSpace), file);

        refused.Status.ShouldBeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (await ScalarAsync($"SELECT count(*)::text FROM builtin_package WHERE package_id = '{packageId}'")).ShouldBe("0");
    }

    [Fact]
    public async Task ATicketOfARevokedKey_IsRefused401()
    {
        var key = await CreateAgentKeyAsync(_owner.Jwt);
        var packageId = Unique("Acme.Revoked");
        var file = PackageFiles.Zip(packageId);
        var ticket = await PrepareOverMcpAsync(key, packageId, "1.0.0", file);
        var payload = await PayloadOfAsync(ticket);

        await ExecuteAsync($"UPDATE user_account_api_key SET is_disabled = true WHERE id = {payload.ApiKeyId}");

        var refused = await UploadAsync(ticket["uploadUrl"]!.GetValue<string>(), file);

        refused.Status.ShouldBe(HttpStatusCode.Unauthorized, refused.Raw);
        (await VersionsAsync(packageId)).ShouldBe("0");
    }

    // ── The ticket authorizes nothing else ──────────────────────────────────

    [Fact]
    public async Task TheTicket_AuthenticatesNoOtherRoute_AsAKeyOrABearer()
    {
        var packageId = Unique("Acme.Elsewhere");
        var file = PackageFiles.Zip(packageId);
        var url = (await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file))["uploadUrl"]!.GetValue<string>();
        var ticket = url[(url.LastIndexOf('/') + 1)..];

        foreach (var (header, value) in new[] { ("X-API-KEY", ticket), ("Authorization", $"Bearer {ticket}") })
        {
            using var push = new HttpRequestMessage(HttpMethod.Post, new Uri(_fixture.BaseAddress, $"/api/v2/packages/{packageId}/versions?version=1.0.0")) { Content = new ByteArrayContent(file) };
            using var list = new HttpRequestMessage(HttpMethod.Get, new Uri(_fixture.BaseAddress, "/api/v2/packages"));

            push.Headers.TryAddWithoutValidation(header, value);
            push.Headers.Add("X-Space-Id", "1");
            list.Headers.TryAddWithoutValidation(header, value);
            list.Headers.Add("X-Space-Id", "1");

            (await _anonymous.SendAsync(push)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, header);
            (await _anonymous.SendAsync(list)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized, header);
        }

        (await VersionsAsync(packageId)).ShouldBe("0");
    }

    [Fact]
    public async Task TheUploadRoute_TakesNoOtherCredential()
    {
        var packageId = Unique("Acme.KeyOnly");
        var file = PackageFiles.Zip(packageId);

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_fixture.BaseAddress, $"{PackageUploadUrls.Path}/not-a-ticket")) { Content = new ByteArrayContent(file) };

        request.Headers.Add("X-API-KEY", _owner.ApiKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _owner.Jwt);

        using var response = await _anonymous.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().ShouldContain("PackageUploadTicket");
    }

    // ── The gate ────────────────────────────────────────────────────────────

    [Fact]
    public async Task OverRest_AnAgentsTicket_IsALowChange_428WithoutAKey_200WithOne()
    {
        var packageId = Unique("Acme.Rest");
        var body = new { version = "1.0.0", sizeBytes = 10, sha256 = new string('a', 64) };

        var withoutKey = await SendAsAgentAsync(packageId, body, idempotencyKey: null);
        var withKey = await SendAsAgentAsync(packageId, body, idempotencyKey: Guid.NewGuid().ToString("N"));
        var byOwner = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"/api/v2/packages/{packageId}/upload-tickets", body);

        withoutKey.Status.ShouldBe((HttpStatusCode)428, withoutKey.Raw);
        withKey.Status.ShouldBe(HttpStatusCode.OK, withKey.Raw);
        withKey.Body!["data"]!["curl"]!.GetValue<string>().ShouldStartWith("curl -sS --fail-with-body -T '<file>' -X POST -H 'Content-Type: application/octet-stream' '");
        byOwner.Status.ShouldBe(HttpStatusCode.OK, byOwner.Raw);
    }

    [Fact]
    public async Task AReadOnlySpace_RefusesTheAgentATicket()
    {
        var administrator = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SystemAdministrator, null);
        var api = new DeliveryApi(_fixture.Client);

        (await api.SendAsync(administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = (int)AgentAccess.ReadOnly, mediumRiskMode = 1 })).Status.ShouldBe(HttpStatusCode.OK);

        try
        {
            var file = PackageFiles.Zip("read-only");
            await using var client = await ConnectAsync(_agentKey);

            var refused = await client.CallToolAsync(McpTools.PreparePackageUpload, Arguments(Unique("Acme.ReadOnly"), "1.0.0", file));

            refused.IsError.GetValueOrDefault().ShouldBeTrue();
            Structured(refused)["errorKind"]!.GetValue<string>().ShouldBe("AiAgentWritesDisabled");
        }
        finally
        {
            await api.SendAsync(administrator, Credential.Jwt, null, HttpMethod.Put, Policy, new { spaceId = 1, agentAccess = (int)AgentAccess.Enabled, mediumRiskMode = 1 });
        }
    }

    // ── Page mode: an agent without a shell ─────────────────────────────────

    // The whole shell-less flow: a page ticket over MCP (no size or SHA-256), the person uploads from the page (which declares both), and the
    // agent's wait says it is stored and as which version (none was named: the version rule picked it), then points at the recipes.
    [Fact]
    public async Task WithoutAShell_APageTicket_ThePagesUpload_AndTheWait_TellTheAgentTheStoredVersion()
    {
        var packageId = Unique("Acme.Shellless");
        var file = PackageFiles.Zip(packageId);
        await using var client = await ConnectAsync(_agentKey);

        var prepared = await CallToolAsync(client, McpTools.PreparePackageUpload, new() { ["packageId"] = packageId, ["mode"] = "page", ["spaceId"] = 1 });
        var ticket = Structured(prepared)["data"]!;
        var ticketId = ticket["ticketId"]!.GetValue<string>();

        ticket["mode"]!.GetValue<string>().ShouldBe("Page");
        ticket["curl"].ShouldBeNull("a page ticket names no file, so no curl could upload with it as it is");
        Structured(prepared)["nextStep"]!.GetValue<string>().ShouldContain($"{McpTools.WaitUpload} with ticketId {ticketId}");
        ticket["uploadUrl"]!.GetValue<string>().ShouldNotContain(ticketId, Case.Insensitive, "the public id is not the ticket");

        var pending = await CallToolAsync(client, McpTools.WaitUpload, new() { ["ticketId"] = ticketId, ["waitSeconds"] = 1 });

        Structured(pending)["data"]!["state"]!.GetValue<string>().ShouldBe("Pending");
        Structured(pending)["nextStep"]!.GetValue<string>().ShouldContain("No file has arrived yet");

        var uploaded = await UploadFromPageAsync(ticket["uploadUrl"]!.GetValue<string>(), file, file.Length, Sha(file).ToUpperInvariant(), _owner.Jwt);

        uploaded.Status.ShouldBe(HttpStatusCode.OK, uploaded.Raw);

        var done = await CallToolAsync(client, McpTools.WaitUpload, new() { ["ticketId"] = ticketId, ["waitSeconds"] = 5 });
        var status = Structured(done)["data"]!;
        var version = status["version"]!.GetValue<string>();

        status["state"]!.GetValue<string>().ShouldBe("Uploaded");
        version.ShouldBe(uploaded.Body!["data"]!["package"]!["version"]!.GetValue<string>(), "the version the rule picked, as stored");
        (status["sizeBytes"]!.GetValue<long>(), status["sha256"]!.GetValue<string>()).ShouldBe((file.LongLength, Sha(file)));
        Structured(done)["nextStep"]!.GetValue<string>().ShouldContain($"{McpTools.RecommendRecipes} with packageId {packageId} and version {version}");
        (await VersionsAsync(packageId)).ShouldBe("1");
    }

    // The status read is the owner's alone: the person the ticket was issued to reads it over REST (session or key); anyone else gets 404.
    [Fact]
    public async Task TheStatusRead_IsTheOwnersAlone()
    {
        var ticketId = (await PrepareOverMcpAsync(_agentKey, Unique("Acme.Owner"), "1.0.0", PackageFiles.Zip("owner")))["ticketId"]!.GetValue<string>();
        var stranger = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        var mine = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticketId}");
        var theirs = await stranger.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticketId}");
        var unknown = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/package-upload-tickets/{new string('0', 32)}");

        mine.Status.ShouldBe(HttpStatusCode.OK, mine.Raw);
        (mine.Body!["data"]!["state"]!.GetValue<string>(), mine.Body!["data"]!["mode"]!.GetValue<string>()).ShouldBe(("Pending", "Curl"));
        theirs.Status.ShouldBe(HttpStatusCode.NotFound, theirs.Raw);
        unknown.Status.ShouldBe(HttpStatusCode.NotFound, unknown.Raw);
    }

    // The page measured the whole file but only part of it arrived (no Content-Length to give it away): nothing is stored, the status says why,
    // and the same link then takes the whole file.
    [Fact]
    public async Task APageUpload_CutOff_IsRefused_StoresNothing_AndTheStatusSaysWhy()
    {
        var packageId = Unique("Acme.Cut");
        var file = PackageFiles.Zip(packageId);
        var ticket = await PreparePageAsync(packageId, "7.0.0");

        var cut = await UploadFromPageAsync(ticket["uploadUrl"]!.GetValue<string>(), file[..^7], file.Length, Sha(file), _owner.Jwt, chunked: true);

        cut.Status.ShouldBe(HttpStatusCode.BadRequest, cut.Raw);
        cut.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadSizeMismatch");
        (await VersionsAsync(packageId)).ShouldBe("0");

        var failed = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticket["ticketId"]!.GetValue<string>()}");

        failed.Body!["data"]!["state"]!.GetValue<string>().ShouldBe("Failed", failed.Raw);
        failed.Body!["data"]!["error"]!.GetValue<string>().ShouldContain("nothing was stored");

        (await UploadFromPageAsync(ticket["uploadUrl"]!.GetValue<string>(), file, file.Length, Sha(file), _owner.Jwt)).Status.ShouldBe(HttpStatusCode.OK);
        (await VersionsAsync(packageId)).ShouldBe("1");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("size only")]
    [InlineData("not hex")]
    [InlineData("other digest")]
    public async Task APageUpload_ThatDoesNotDeclareTheFileItSends_IsRefused400_AndStoresNothing(string declaration)
    {
        var packageId = Unique("Acme.Declare");
        var file = PackageFiles.Zip(packageId);
        var ticket = await PreparePageAsync(packageId, "1.0.0");
        var url = ticket["uploadUrl"]!.GetValue<string>();

        var refused = declaration switch
        {
            "none" => await UploadFromPageAsync(url, file, null, null, _owner.Jwt),
            "size only" => await UploadFromPageAsync(url, file, file.Length, null, _owner.Jwt),
            "not hex" => await UploadFromPageAsync(url, file, file.Length, "zz", _owner.Jwt),
            _ => await UploadFromPageAsync(url, file, file.Length, Sha(PackageFiles.Zip("another")), _owner.Jwt)
        };

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe(declaration == "other digest" ? "UploadDigestMismatch" : "UploadDeclarationMissing");
        (await VersionsAsync(packageId)).ShouldBe("0");
    }

    // A page ticket binds no digest, and its URL passed through the model's context: the ticket alone (or with an agent's key, or someone else's
    // session) stores nothing; only the signed-in session of the person it was issued to does.
    [Fact]
    public async Task APageUpload_StoresOnlyFromTheOwnersSignedInSession()
    {
        var packageId = Unique("Acme.Session");
        var file = PackageFiles.Zip(packageId);
        var ticket = await PreparePageAsync(packageId, "1.0.0");
        var url = ticket["uploadUrl"]!.GetValue<string>();
        var stranger = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

        var anonymous = await UploadFromPageAsync(url, file, file.Length, Sha(file));
        var someoneElse = await UploadFromPageAsync(url, file, file.Length, Sha(file), stranger.Jwt);
        var withAgentKey = await UploadWithKeyAsync(url, file, _agentKey);

        foreach (var refused in new[] { anonymous, someoneElse, withAgentKey })
        {
            refused.Status.ShouldBe(HttpStatusCode.Unauthorized, refused.Raw);
            refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("UploadSignInRequired", refused.Raw);
        }

        (await VersionsAsync(packageId)).ShouldBe("0");

        var refusedStatus = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticket["ticketId"]!.GetValue<string>()}");

        refusedStatus.Body!["data"]!["state"]!.GetValue<string>().ShouldBe("Failed", "the refusals are recorded for the agent's wait, the ticket not used up");
        refusedStatus.Body!["data"]!["error"]!.GetValue<string>().ShouldContain("signed in to Squid");

        var owners = await UploadFromPageAsync(url, file, file.Length, Sha(file), _owner.Jwt);

        owners.Status.ShouldBe(HttpStatusCode.OK, owners.Raw);
        (await VersionsAsync(packageId)).ShouldBe("1");
    }

    // The status routes live outside api/v2/packages: a package named upload-tickets still lists and reads its versions there.
    [Fact]
    public async Task APackageNamedUploadTickets_KeepsItsOwnRoutes()
    {
        const string packageId = "upload-tickets";
        var version = $"1.0.{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 1_000_000}";
        var file = PackageFiles.Zip($"{packageId}-{version}");
        var ticket = await PrepareOverMcpAsync(_agentKey, packageId, version, file);

        (await UploadAsync(ticket["uploadUrl"]!.GetValue<string>(), file)).Status.ShouldBe(HttpStatusCode.OK);

        var versions = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/packages/{packageId}/versions");
        var read = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/packages/{packageId}/versions/{version}");
        var status = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticket["ticketId"]!.GetValue<string>()}");

        versions.Status.ShouldBe(HttpStatusCode.OK, versions.Raw);
        versions.Raw.ShouldContain(version);
        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        status.Body!["data"]!["state"]!.GetValue<string>().ShouldBe("Uploaded", status.Raw);
    }

    // An agent that knew size and SHA-256 binds them even in page mode: the digest binds the file, so the ticket alone uploads it, as curl does.
    [Fact]
    public async Task APageTicketThatNamesItsFile_UploadsWithTheTicketAlone()
    {
        var packageId = Unique("Acme.PageBound");
        var file = PackageFiles.Zip(packageId);
        await using var client = await ConnectAsync(_agentKey);

        var ticket = Structured(await CallToolAsync(client, McpTools.PreparePackageUpload, new() { ["packageId"] = packageId, ["version"] = "1.0.0", ["mode"] = "page", ["sizeBytes"] = file.LongLength, ["sha256"] = Sha(file), ["spaceId"] = 1 }))["data"]!;

        (await UploadAsync(ticket["uploadUrl"]!.GetValue<string>(), file)).Status.ShouldBe(HttpStatusCode.OK);
        (await VersionsAsync(packageId)).ShouldBe("1");
    }

    private async Task<RoutingAnswer> UploadWithKeyAsync(string url, byte[] body, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };

        request.Headers.Add("X-API-KEY", apiKey);
        request.Headers.TryAddWithoutValidation(PackageUploadHeaders.SizeBytes, body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(PackageUploadHeaders.Sha256, Sha(body));

        using var response = await _anonymous.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    // Pin: a curl ticket ignores what an upload declares (the file it names is the bound), and its answer only gained the public id and mode.
    [Fact]
    public async Task ACurlTicket_IgnoresAPagesDeclaration_AndItsStatusIsUploaded()
    {
        var packageId = Unique("Acme.CurlPin");
        var file = PackageFiles.Zip(packageId);
        var ticket = await PrepareOverMcpAsync(_agentKey, packageId, "1.0.0", file);

        (await UploadFromPageAsync(ticket["uploadUrl"]!.GetValue<string>(), file, 1, new string('0', 64))).Status.ShouldBe(HttpStatusCode.OK);

        var status = await _owner.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, $"/api/v2/package-upload-tickets/{ticket["ticketId"]!.GetValue<string>()}");

        (status.Body!["data"]!["state"]!.GetValue<string>(), status.Body!["data"]!["version"]!.GetValue<string>()).ShouldBe(("Uploaded", "1.0.0"), status.Raw);
        ticket["curl"]!.GetValue<string>().ShouldStartWith("curl -sS --fail-with-body -T '<file>'");
    }

    private async Task<JsonNode> PreparePageAsync(string packageId, string version)
    {
        await using var client = await ConnectAsync(_agentKey);

        return Structured(await CallToolAsync(client, McpTools.PreparePackageUpload, new() { ["packageId"] = packageId, ["version"] = version, ["mode"] = "page", ["spaceId"] = 1 }))["data"]!;
    }

    private static async Task<CallToolResult> CallToolAsync(McpClient client, string tool, Dictionary<string, object> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);

        result.IsError.GetValueOrDefault().ShouldBeFalse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));

        return result;
    }

    // As the upload page sends it: the raw file, its size and SHA-256 in the declaration headers and, for a page ticket, the signed-in person's
    // own session (their JWT); no other credential. Chunked: no
    // Content-Length, as a client that streams without announcing the size.
    private async Task<RoutingAnswer> UploadFromPageAsync(string url, byte[] body, long? sizeBytes, string sha256, string sessionJwt = null, bool chunked = false)
    {
        HttpContent content = chunked ? new StreamContent(new NonSeekableStream(body)) : new ByteArrayContent(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };

        if (sizeBytes != null) request.Headers.TryAddWithoutValidation(PackageUploadHeaders.SizeBytes, sizeBytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (sha256 != null) request.Headers.TryAddWithoutValidation(PackageUploadHeaders.Sha256, sha256);
        if (sessionJwt != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessionJwt);

        using var response = await _anonymous.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<JsonNode> PrepareOverMcpAsync(string apiKey, string packageId, string version, byte[] file, string idempotencyKey = null) => Structured(await CallPrepareOverMcpAsync(apiKey, packageId, version, file, idempotencyKey))["data"]!;

    private async Task<CallToolResult> CallPrepareOverMcpAsync(string apiKey, string packageId, string version, byte[] file, string idempotencyKey = null)
    {
        await using var client = await ConnectAsync(apiKey);
        var arguments = Arguments(packageId, version, file);

        if (idempotencyKey != null) arguments["idempotencyKey"] = idempotencyKey;

        var result = await client.CallToolAsync(McpTools.PreparePackageUpload, arguments);

        result.IsError.GetValueOrDefault().ShouldBeFalse(string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)));

        return result;
    }

    private static Dictionary<string, object> Arguments(string packageId, string version, byte[] file) => new() { ["packageId"] = packageId, ["version"] = version, ["sizeBytes"] = file.LongLength, ["sha256"] = Sha(file), ["spaceId"] = 1 };

    private async Task<McpClient> ConnectAsync(string apiKey)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_fixture.BaseAddress, McpEndpoint.Path), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["X-API-KEY"] = apiKey, ["X-Space-Id"] = "1" } });

        return await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = CurrentProtocol });
    }

    // A client that knows nothing but the URL: no API key, no space header, the file as the raw body.
    private async Task<RoutingAnswer> UploadAsync(string url, byte[] body)
    {
        using var response = await _anonymous.PostAsync(url, new ByteArrayContent(body));
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<RoutingAnswer> SendAsAgentAsync(string packageId, object body, string idempotencyKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v2/packages/{packageId}/upload-tickets") { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        request.Headers.Add("X-API-KEY", _agentKey);
        request.Headers.Add("X-Space-Id", "1");

        if (idempotencyKey != null) request.Headers.Add("Idempotency-Key", idempotencyKey);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private async Task<string> CreateAgentKeyAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users/me/api-keys") { Content = new StringContent(JsonSerializer.Serialize(new { purpose = $"upload ticket e2e {Guid.NewGuid():N}", kind = (int)ApiKeyKind.AiAgent }), Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(HttpStatusCode.OK, raw);

        return JsonNode.Parse(raw)!["data"]!["apiKey"]!.GetValue<string>();
    }

    // ── Tickets ─────────────────────────────────────────────────────────────

    private Task<PackageUploadTicketPayload> PayloadOfAsync(JsonNode ticket) => Task.FromResult(Codec().ReadSigned(TicketOf(ticket["uploadUrl"]!.GetValue<string>())));

    private string Issue(PackageUploadTicketPayload payload) => Codec().Issue(payload);

    private PackageUploadTicketCodec Codec() => _fixture.Services.GetRequiredService<PackageUploadTicketCodec>();

    private string UrlFor(string ticket) => $"{_fixture.BaseAddress.ToString().TrimEnd('/')}{PackageUploadUrls.Path}/{ticket}";

    private static string TicketOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    private static string Rewrite(string url, string from, string to)
    {
        var ticket = TicketOf(url);
        var segments = ticket.Split('.');
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(segments[1]));

        json.ShouldContain(from);

        return $"{url[..(url.Length - ticket.Length)]}{segments[0]}.{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json.Replace(from, to)))}.{segments[2]}";
    }

    private static JsonNode Structured(CallToolResult result) => JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!;

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string Unique(string prefix) => $"{prefix}.{Guid.NewGuid():N}"[..(prefix.Length + 13)];

    private static long SlotNow() => DateTimeOffset.UtcNow.UtcTicks / PackageUploadTicketCodec.Lifetime.Ticks;

    // An incompressible zip (random bytes, stored) of about sizeBytes, generated in memory.
    private static byte[] LargeZip(int sizeBytes)
    {
        using var buffer = new MemoryStream();

        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("site/large.bin", System.IO.Compression.CompressionLevel.NoCompression).Open();
            var chunk = new byte[1024 * 1024];

            for (var written = 0; written < sizeBytes; written += chunk.Length)
            {
                Random.Shared.NextBytes(chunk);
                entry.Write(chunk);
            }
        }

        return buffer.ToArray();
    }

    // ── Shell ───────────────────────────────────────────────────────────────

    private static bool CurlIsInstalled() => !OperatingSystem.IsWindows() && (File.Exists("/usr/bin/curl") || File.Exists("/bin/curl") || File.Exists("/usr/local/bin/curl"));

    private static async Task<(int ExitCode, string Output)> RunShellAsync(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));

        return (process.ExitCode, process.ExitCode == 0 ? output : $"curl failed ({process.ExitCode}); run the command by hand to see why: {error}{output}");
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<string> VersionsAsync(string packageId) => ScalarAsync($"SELECT count(*)::text FROM builtin_package WHERE package_id = '{packageId}'");

    private Task<string> ScalarAsync(string sql) => _fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    private Task ExecuteAsync(string sql) => _fixture.Run<SquidDbContext, int>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return await command.ExecuteNonQueryAsync();
    });
}
