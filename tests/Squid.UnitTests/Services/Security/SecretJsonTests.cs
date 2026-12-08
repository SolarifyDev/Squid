using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Security;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Services.Security;

public class SecretJsonTests
{
    private static readonly JsonSerializerOptions PascalOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { SecretJson.OmitSecretFields } } };

    public static IEnumerable<object[]> Options()
    {
        yield return [IdempotencyJson.ResponseOptions];
        yield return [PascalOptions];
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void Redact_LeavesOutSecretFields_AtTheTop_InNestedObjects_AndInCollections(JsonSerializerOptions options)
    {
        var json = SecretJson.Redact(Sample(), options).ToJsonString();

        json.ShouldNotContain("top-hidden");
        json.ShouldNotContain("nested-hidden");
        json.ShouldNotContain("listed-hidden");
        json.ShouldContain("top-shown");
        json.ShouldContain("nested-shown");
        json.ShouldContain("listed-shown");
    }

    [Theory]
    [MemberData(nameof(Options))]
    public void Redact_NullsASecretWhenField_OnlyWhereItsFlagIsSet(JsonSerializerOptions options)
    {
        var json = SecretJson.Redact(Sample(), options).ToJsonString();

        json.ShouldNotContain("flagged-note");
        json.ShouldContain("plain-note");
    }

    [Fact]
    public void Redact_DoesNotTouchTheObject()
    {
        var sample = Sample();

        SecretJson.Redact(sample, PascalOptions);

        sample.Secret.ShouldBe("top-hidden");
        sample.Child.Secret.ShouldBe("nested-hidden");
        sample.Items.Select(i => i.Secret).ShouldBe(["listed-hidden"]);
        sample.Notes.Select(n => n.Note).ShouldBe(["flagged-note", "plain-note"]);
    }

    [Fact]
    public void Redact_OfNothing_IsNothing()
    {
        SecretJson.Redact(null, PascalOptions).ShouldBeNull();
    }

    private static Outer Sample() => new()
    {
        Name = "top-shown",
        Secret = "top-hidden",
        Child = new Inner { Name = "nested-shown", Secret = "nested-hidden" },
        Items = [new Inner { Name = "listed-shown", Secret = "listed-hidden" }],
        Notes = [new Flagged { Hidden = true, Note = "flagged-note" }, new Flagged { Hidden = false, Note = "plain-note" }]
    };

    private sealed class Outer
    {
        public string Name { get; set; }

        [SecretField] public string Secret { get; set; }

        public Inner Child { get; set; }

        public List<Inner> Items { get; set; }

        public Flagged[] Notes { get; set; }
    }

    private sealed class Inner
    {
        public string Name { get; set; }

        [SecretField] public string Secret { get; set; }
    }

    private sealed class Flagged
    {
        public bool Hidden { get; set; }

        [SecretWhen(nameof(Hidden))] public string Note { get; set; }
    }
}
