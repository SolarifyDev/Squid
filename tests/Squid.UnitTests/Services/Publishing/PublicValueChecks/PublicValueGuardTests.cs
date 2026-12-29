using System.Collections.Generic;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Publishing.PublicValueChecks;

public class PublicValueGuardTests
{
    private const string Private = "VITE_STRIPE=sk_live_abc123def456\nVITE_TITLE=Shop";

    private readonly PublicValueTestSupport _support = new();

    [Fact]
    public async Task WhatLooksPrivate_IsRefusedUntilAPersonNamesIt_AndThenKept()
    {
        _support.PersonIsThere = true;

        var package = _support.Package("shop", (".env", Private));

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package))).ShouldSatisfyAllConditions(e => e.Values.Select(v => (v.Name, v.File)).ShouldBe([("VITE_STRIPE", ".env")]), e => e.Message.ShouldContain("VITE_STRIPE (.env)"), e => e.Message.ShouldNotContain("sk_live"));
        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package, "vite_stripe", "VITE_TITLE"));

        _support.Stored.Rows.ShouldBeEmpty();

        await PublishAsync(package, "VITE_STRIPE", "VITE_TITLE");

        _support.Stored.Rows.ShouldHaveSingleItem().ShouldSatisfyAllConditions(r => r.Name.ShouldBe("VITE_STRIPE"), r => r.ConfirmedBy.ShouldBe(PublicValueTestSupport.UserId), r => r.PackageId.ShouldBe("shop"));

        await PublishAsync(package);

        _support.Stored.Rows.Count.ShouldBe(1);
    }

    // Whoever calls without a person behind it may name what it likes: an API key, an AI agent, a run.
    [Fact]
    public async Task ANameFromAnybodyButAPerson_DoesNotCount()
    {
        _support.PersonIsThere = false;

        var package = _support.Package("shop", (".env", Private));

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package, "VITE_STRIPE"))).Message.ShouldContain(PublicValuesNotConfirmedException.OnlyAPerson);

        _support.Stored.Rows.ShouldBeEmpty();
        _support.Guard.EnsureNamed(await _support.Guard.ReviewAsync(package, CancellationToken.None), ["VITE_STRIPE"]);
    }

    [Theory]
    [InlineData("the same", false)]
    [InlineData("value", true)]
    [InlineData("name", true)]
    [InlineData("package", true)]
    [InlineData("space", true)]
    [InlineData("key", true)]
    public async Task AConfirmation_CountsOnlyWhileNothingItCoversChanged(string changed, bool asksAgain)
    {
        _support.PersonIsThere = true;

        await PublishAsync(_support.Package("shop", (".env", Private)), "VITE_STRIPE");

        if (changed == "key") _support.Hasher = PublicValueTestSupport.HasherWith("a new key");

        var next = changed switch
        {
            "value" => _support.Package("shop", (".env", Private.Replace("456", "457"))),
            "name" => _support.Package("shop", (".env", Private.Replace("VITE_STRIPE", "VITE_STRIPE_2"))),
            "package" => _support.Package("shop2", (".env", Private)),
            "space" => InSpace(4),
            _ => _support.Package("Shop", (".env.local", Private))
        };

        if (asksAgain) await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(next));
        else await PublishAsync(next);
    }

    // The file is the same, but the stored hashes were made with a key that is no longer there: they match each other and prove nothing.
    [Fact]
    public async Task AVersionRecordedWithAnEarlierKey_IsAskedAboutEveryTime()
    {
        _support.PersonIsThere = true;

        var package = _support.Package("shop", (".env", Private));

        await PublishAsync(package, "VITE_STRIPE");

        _support.Hasher = PublicValueTestSupport.HasherWith("a new key");

        for (var i = 0; i < 2; i++)
        {
            await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package));
            (await PublishAsync(package, "VITE_STRIPE")).ShouldHaveSingleItem().ValueHash.ShouldBeNull();
        }
    }

    [Fact]
    public async Task WithoutAKey_EveryPublishAsks()
    {
        _support.PersonIsThere = true;
        _support.Hasher = PublicValueTestSupport.HasherWith("");

        var package = _support.Package("shop", (".env", Private));

        await PublishAsync(package, "VITE_STRIPE");
        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ByOtherRules_NothingIsTakenForHarmless(int apart)
    {
        var package = _support.Package("shop", (".env", Private));

        package.PublicValues = (PublicValueRecord.Read(package) with { Rules = PublicValueRecord.CurrentRules + apart }).Serialize();

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishAsync(package))).Values.Select(v => v.Name).ShouldBe(["VITE_STRIPE", "VITE_TITLE"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"rules\":1,\"sha256\":\"ab12\",\"values\":[{}],\"notRead\":[]}")]
    [InlineData("{\"rules\":1,\"sha256\":\"another\",\"values\":[],\"notRead\":[]}")]
    public async Task WhatIsNotKnown_IsNotPublished_WhateverAPersonConfirms(string stored)
    {
        _support.PersonIsThere = true;

        var package = _support.Package("shop", (".env", "VITE_TITLE=Shop"));
        package.PublicValues = stored;

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishAsync(package, "VITE_TITLE"))).Message.ShouldContain("Upload the same files again");
    }

    [Fact]
    public async Task AFileThatWasNotRead_IsNotPublished_WhateverAPersonConfirms()
    {
        _support.PersonIsThere = true;

        var package = _support.Package("shop", (".env", "VITE_TITLE=Shop"));
        package.PublicValues = (PublicValueRecord.Read(package) with { NotRead = [".env.local"] }).Serialize();

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishAsync(package, ".env.local"))).Message.ShouldContain(".env.local");
    }

    [Fact]
    public async Task WhatIsShown_HasNamesAndFiles_AndNothingMadeFromAValue()
    {
        _support.PersonIsThere = true;

        var package = _support.Package("shop", (".env", Private + "\nVITE_STRIPE=harmless"), (".env.local", "VITE_STRIPE=sk_live_other12345"));

        await PublishAsync(package, "VITE_STRIPE");

        package.PublicValues = _support.Package("shop", (".env", Private + "\nVITE_STRIPE=harmless"), (".env.local", "VITE_STRIPE=sk_live_new9876543")).PublicValues;

        var shown = (await _support.Guard.ReviewAsync(package, CancellationToken.None)).Shown;

        shown.Select(v => (v.Name, v.File, v.LooksPrivate, v.Confirmed)).ShouldBe([("VITE_STRIPE", ".env", true, true), ("VITE_TITLE", ".env", false, false), ("VITE_STRIPE", ".env.local", true, false)]);
        shown[0].GetType().GetProperties().Select(p => p.Name).ShouldBe(["Name", "File", "LooksPrivate", "Confirmed"], "nothing else is ever said of a value");
    }

    [Fact]
    public async Task TheEvent_SaysTheNameAndThePackage_AndNoMore()
    {
        _support.PersonIsThere = true;

        await PublishAsync(_support.Package("shop", (".env", Private), (".env.local", Private.Replace("456", "457"))), "VITE_STRIPE");

        var recorded = _support.Events.ShouldHaveSingleItem();

        recorded.SpaceId.ShouldBe(3);
        System.Text.Json.JsonSerializer.Serialize(recorded.References).ShouldBe("{\"DocumentType\":\"PublicValueConfirmation\",\"Name\":\"VITE_STRIPE (shop)\",\"DocumentId\":null}");
        _support.Stored.Rows.Count.ShouldBe(2);
    }

    private BuiltInPackage InSpace(int spaceId)
    {
        var package = _support.Package("shop", (".env", Private));
        package.SpaceId = spaceId;
        package.PublicValues = PublicValueRecord.Of(new FoundPublicValues(Squid.Core.Services.Publishing.Inspectors.Variables.PublicValues.Read(".env", Private), []), spaceId, "shop", package.Sha256, _support.Hasher).Serialize();

        return package;
    }

    private async Task<IReadOnlyList<PublicValueConfirmation>> PublishAsync(BuiltInPackage package, params string[] names)
    {
        var confirmed = _support.Guard.Confirm(await _support.Guard.ReviewAsync(package, CancellationToken.None), names);

        await _support.Guard.StoreAsync(confirmed, CancellationToken.None);

        return confirmed;
    }
}
