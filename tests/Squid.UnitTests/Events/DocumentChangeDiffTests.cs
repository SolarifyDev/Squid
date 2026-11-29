using Squid.Core.Services.Events;
using Squid.Message.Attributes;

namespace Squid.UnitTests.Events;

public class DocumentChangeDiffTests
{
    private sealed class Proxy
    {
        public string Host { get; set; }
        [SecretField] public string Password { get; set; }
    }

    private sealed class Settings
    {
        public string Url { get; set; }
        [SecretField] public string Token { get; set; }
        public bool Flag { get; set; }
        public List<int> Ids { get; set; }
        public Proxy Proxy { get; set; }
    }

    [Fact]
    public void Unchanged_ReportsNothing()
    {
        var settings = new Settings { Url = "a", Token = "t", Ids = new() { 1 }, Proxy = new Proxy { Host = "h" } };
        var copy = new Settings { Url = "a", Token = "t", Ids = new() { 1 }, Proxy = new Proxy { Host = "h" } };

        DocumentChangeDiff.Compare(settings, copy, "Endpoint").ShouldBeEmpty();
    }

    [Fact]
    public void ChangedValue_ReportsOldAndNew_UnderThePrefix()
    {
        var change = DocumentChangeDiff.Compare(new Settings { Url = "a" }, new Settings { Url = "b" }, "Endpoint").ShouldHaveSingleItem();

        change.Field.ShouldBe("Endpoint.Url");
        change.OldValue.ShouldBe("a");
        change.NewValue.ShouldBe("b");
        change.IsSecret.ShouldBeFalse();
    }

    [Fact]
    public void ChangedSecret_ReportsOnlyThatItChanged()
    {
        var change = DocumentChangeDiff.Compare(new Settings { Token = "old-secret" }, new Settings { Token = "new-secret" }, null).ShouldHaveSingleItem();

        change.Field.ShouldBe("Token");
        change.IsSecret.ShouldBeTrue();
        change.OldValue.ShouldBeNull();
        change.NewValue.ShouldBeNull();
    }

    [Fact]
    public void NestedObject_IsWalked_AndItsSecretsMasked()
    {
        var changes = DocumentChangeDiff.Compare(new Settings { Proxy = new Proxy { Host = "h1", Password = "p1" } }, new Settings { Proxy = new Proxy { Host = "h2", Password = "p2" } }, "Endpoint");

        changes.ShouldContain(c => c.Field == "Endpoint.Proxy.Host" && c.OldValue == "h1" && c.NewValue == "h2");
        changes.ShouldContain(c => c.Field == "Endpoint.Proxy.Password" && c.IsSecret && c.OldValue == null && c.NewValue == null);
    }

    [Fact]
    public void NestedObjectAdded_ReportsItsFields()
    {
        DocumentChangeDiff.Compare(new Settings(), new Settings { Proxy = new Proxy { Host = "h" } }, null).ShouldContain(c => c.Field == "Proxy.Host" && c.OldValue == null && c.NewValue == "h");
    }

    [Fact]
    public void ListsAndPrimitives_CompareByValue()
    {
        var changes = DocumentChangeDiff.Compare(new Settings { Ids = new() { 1 }, Flag = false }, new Settings { Ids = new() { 1, 2 }, Flag = true }, null);

        changes.ShouldContain(c => c.Field == "Ids" && c.OldValue == "[1]" && c.NewValue == "[1,2]");
        changes.ShouldContain(c => c.Field == "Flag" && c.OldValue == "False" && c.NewValue == "True");
    }
}
