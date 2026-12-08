using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: VariableSetController's canonical and legacy routes over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a
/// real, isolated Postgres database, with callers holding real built-in roles through teams. Sensitive values are read back masked on every
/// route, a masked value posted back keeps the stored secret (checked by decrypting what Postgres holds), and a save over a newer version is
/// a real 409.
/// </summary>
[Trait("Category", "E2E")]
public class VariableSetCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<VariableSetCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/variable-sets";
    private const string Mask = "***SENSITIVE***";
    private const string Secret = "s3cret-value";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<VariableSetCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;
    private PinnedProject _project;

    public VariableSetCanonicalRoutesE2ETests(ApiHostE2EFixture<VariableSetCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
        _project = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"variables-{Guid.NewGuid():N}");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Create_Answers201_WithALocationThatReadsTheSet_SecretsMasked(Credential credential)
    {
        var created = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, Set("created", 1, null));
        var id = created.Data!["variableSet"]!["id"]!.GetValue<int>();

        created.Status.ShouldBe(HttpStatusCode.Created, created.Raw);
        created.Header("Location").ShouldBe($"{Base}/{id}");

        var read = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, created.Header("Location"));
        var variables = read.Data!["variableSet"]!["variables"]!.AsArray();

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        read.Data!["variableSet"]!["id"]!.GetValue<int>().ShouldBe(id);
        variables.Single(v => v!["name"]!.GetValue<string>() == "Secret")!["value"]!.GetValue<string>().ShouldBe(Mask);
        read.Raw.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task Read_AnswersTheSameBodyAsTheLegacyRead()
    {
        var id = await CreateAsync("same");

        var legacy = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/variable-sets/detail/{id}");
        var canonical = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{id}");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Replace_WithTheMaskPostedBack_KeepsTheStoredSecret(Credential credential)
    {
        var id = await CreateAsync("kept");
        var ciphertext = await StoredCiphertextAsync(id);

        var replaced = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}", Set("kept", 1, Mask));

        replaced.Status.ShouldBe(HttpStatusCode.OK, replaced.Raw);
        replaced.Raw.ShouldNotContain(Secret);
        (await StoredSecretAsync(id)).ShouldBe(Secret);
        (await StoredCiphertextAsync(id)).ShouldBe(ciphertext, "a masked value already encrypted at rest should not be decrypted and re-encrypted on every save");
    }

    [Fact]
    public async Task Replace_WithTheMaskPostedBack_MigratesStoredV1CiphertextToV2()
    {
        var id = await CreateAsync("migrate-v1");
        var masterKey = Convert.FromBase64String(_fixture.Services.GetRequiredService<SecuritySetting>().MasterKey);
        var legacyCiphertext = ConstructV1Envelope(Secret, id, masterKey);
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var secret = await repository.Query<Variable>().SingleAsync(v => v.VariableSetId == id && v.Name == "Secret");
            secret.Value = legacyCiphertext;
            await repository.UpdateAsync(secret);
            await unitOfWork.SaveChangesAsync();
        });

        var replaced = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{id}", Set("migrate-v1", 1, Mask));

        replaced.Status.ShouldBe(HttpStatusCode.OK, replaced.Raw);
        (await StoredCiphertextAsync(id)).ShouldStartWith("SQUID_ENCRYPTED_V2:");
        (await StoredSecretAsync(id)).ShouldBe(Secret);
    }

    [Fact]
    public async Task Read_MasksStoredSensitiveValueWithoutDecryptingIt()
    {
        var id = await CreateAsync("bad-ciphertext");
        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var secret = await repository.Query<Variable>().SingleAsync(v => v.VariableSetId == id && v.Name == "Secret");
            secret.Value = "SQUID_ENCRYPTED_V2:invalid";
            await repository.UpdateAsync(secret);
            await unitOfWork.SaveChangesAsync();
        });

        var read = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{id}");

        read.Status.ShouldBe(HttpStatusCode.OK, read.Raw);
        read.Data!["variableSet"]!["variables"]!.AsArray().Single(v => v!["name"]!.GetValue<string>() == "Secret")!["value"]!.GetValue<string>().ShouldBe(Mask);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Replace_OverANewerVersion_IsAConflict_WhichTheLegacyRouteAnswersWithHttp200(Credential credential)
    {
        var id = await CreateAsync("stale");

        await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}", Set("stale", 1, Mask));

        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}", Set("stale", 1, Mask));
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/variable-sets/update", WithId(Set("stale", 1, Mask), id));

        canonical.Status.ShouldBe(HttpStatusCode.Conflict, canonical.Raw);
        canonical.Code.ShouldBe(409);
        legacy.Status.ShouldBe(HttpStatusCode.OK);
        legacy.Raw.ShouldBe(canonical.Raw);
        (await StoredSecretAsync(id)).ShouldBe(Secret);
    }

    [Theory]
    [InlineData(Credential.Jwt, "GET")]
    [InlineData(Credential.ApiKey, "GET")]
    [InlineData(Credential.Jwt, "PUT")]
    [InlineData(Credential.ApiKey, "PUT")]
    [InlineData(Credential.Jwt, "DELETE")]
    [InlineData(Credential.ApiKey, "DELETE")]
    public async Task MissingSet_IsNotFound(Credential credential, string method)
    {
        var answer = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}", method == "PUT" ? Set("missing", null, null) : null);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task SetOfAnotherSpace_IsNotFound()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var foreign = await CreateInSpaceAsync(spaceB);

        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/{foreign}");

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task ReplaceAndDelete_TheRouteIdWins_OverBodyAndQueryIds(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var replaced = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}", WithId(Set("renamed", null, Mask), bystander));
        var deleted = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Delete, $"{Base}/{target}?id={bystander}");

        replaced.Status.ShouldBe(HttpStatusCode.OK, replaced.Raw);
        replaced.Data!["variableSet"]!["id"]!.GetValue<int>().ShouldBe(target);
        deleted.Status.ShouldBe(HttpStatusCode.OK, deleted.Raw);
        (await SetAsync(target)).ShouldBeNull();
        (await SetAsync(bystander))!.Name.ShouldStartWith("bystander-");
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheSameSetsTheLegacyListShows_WithoutAnyValue(Credential credential)
    {
        await CreateAsync("listed");

        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/variable-sets/list?pageIndex=1&pageSize=500");
        var canonical = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(n => n!.ToJsonString()).ShouldBe(legacy.Data!["variableSets"]!.AsArray().Select(n => n!.ToJsonString()), ignoreOrder: true);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacy.Data!["count"]!.GetValue<int>());
        canonical.Raw.ShouldNotContain(Secret);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswers403_WithTheSameEnvelope(Credential credential)
    {
        var body = Set("denied", null, null);

        var legacy = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, "/api/variable-sets/create", body);
        var canonical = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Post, Base, body);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData("POST", "/api/variable-sets/create", "")]
    [InlineData("POST", "/api/variable-sets/update", "")]
    [InlineData("POST", "/api/variable-sets/delete", "")]
    [InlineData("GET", "/api/variable-sets/list", "")]
    [InlineData("GET", "/api/variable-sets/detail/987654", "/987654")]
    public async Task EveryLegacyRoute_AdvertisesDeprecationAndItsSuccessor(string method, string path, string successorTail)
    {
        var answer = await _viewer.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path, method == "POST" ? "{}" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBe("@1796083200");
        answer.Header("Link").ShouldBe($"<{Base}{successorTail}>; rel=\"successor-version\"");
    }

    [Fact]
    public async Task CanonicalList_ShowsOnlyTheRequestSpace()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var caller = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1, spaceB);

        (await SpaceIsolation.ViolationsAsync(_fixture.Client, caller.Jwt, new SpaceScopedList(Base, CreateInSpaceAsync), (1, spaceB))).ShouldBeEmpty();
    }

    [Fact]
    public async Task CanonicalList_ShowsAProjectScopedCallerItsProjectsSets_AndNoOtherProjects()
    {
        var other = await PinnedProject.CreateAsync(_fixture, _owner.Jwt, $"other-{Guid.NewGuid():N}");
        var scoped = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [_project.ProjectId], 1);

        var answer = await scoped.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?ownerType=1&take=500");
        var ids = answer.Data!["items"]!.AsArray().Select(s => s!["id"]!.GetValue<int>()).ToList();

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        ids.ShouldContain(_project.VariableSetId);
        ids.ShouldNotContain(other.VariableSetId);
    }

    private object Set(string name, int? version, string secretValue) => new
    {
        name = $"{name}-{Guid.NewGuid():N}",
        description = "canonical",
        ownerId = _project.ProjectId,
        ownerType = (int)VariableSetOwnerType.Project,
        spaceId = 1,
        version,
        variables = new object[] { new { name = "Plain", value = "visible", type = 1, sortOrder = 1 }, new { name = "Secret", value = secretValue ?? Secret, type = 2, isSensitive = true, sortOrder = 2 } }
    };

    private static JsonNode WithId(object body, int id)
    {
        var node = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(body))!;

        node["id"] = id;

        return node;
    }

    private async Task<int> CreateAsync(string name) => (await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, Set(name, null, null))).Data!["variableSet"]!["id"]!.GetValue<int>();

    private async Task<int> CreateInSpaceAsync(int spaceId)
    {
        var set = new VariableSet { Name = $"iso-{Guid.NewGuid():N}", OwnerType = VariableSetOwnerType.Project, OwnerId = _project.ProjectId, SpaceId = spaceId };

        await _fixture.Run<IVariableDataProvider>(provider => provider.AddVariableSetAsync(set));

        return set.Id;
    }

    private Task<VariableSet> SetAsync(int id) => _fixture.Run<IVariableDataProvider, VariableSet>(provider => provider.GetVariableSetByIdAsync(id, CancellationToken.None));

    private async Task<string> StoredSecretAsync(int setId)
    {
        var stored = await StoredCiphertextAsync(setId);

        return await _fixture.Run<IVariableEncryptionService, string>(encryption => encryption.DecryptAsync(stored, setId));
    }

    private Task<string> StoredCiphertextAsync(int setId)
        => _fixture.Run<IRepository, string>(repository => repository.QueryNoTracking<Variable>(v => v.VariableSetId == setId && v.Name == "Secret").Select(v => v.Value).SingleAsync());

    private static string ConstructV1Envelope(string plaintext, int variableSetId, byte[] masterKey)
    {
        var salt = BitConverter.GetBytes(variableSetId);
        Array.Resize(ref salt, 16);
        using var pbkdf2 = new Rfc2898DeriveBytes(masterKey, salt, 10000, HashAlgorithmName.SHA256);
        var key = pbkdf2.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag);

        var envelope = new byte[nonce.Length + tag.Length + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, envelope, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, envelope, nonce.Length, tag.Length);
        Buffer.BlockCopy(ciphertext, 0, envelope, nonce.Length + tag.Length, ciphertext.Length);

        return $"SQUID_ENCRYPTED:{Convert.ToBase64String(envelope)}";
    }
}
