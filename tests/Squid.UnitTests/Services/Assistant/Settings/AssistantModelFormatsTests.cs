using System.Linq;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Enums.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

public class AssistantModelFormatsTests
{
    private static readonly IModelClient[] Clients = [new OpenAiChatModelClient(null), new AnthropicModelClient(null)];

    [Fact]
    public void BothFormats_AreRegistered_UnderTheirPinnedKinds()
    {
        new ModelClientRegistry(Clients).All.Select(c => c.Kind).ShouldBe(["anthropic", "openai-chat"]);
    }

    [Theory]
    [InlineData("openai-chat", false)]
    [InlineData("anthropic", true)]
    public void EachFormat_DeclaresEndpointKeyAndModelFields(string kind, bool keyRequired)
    {
        var fields = new ModelClientRegistry(Clients).Resolve(kind).Describe().Fields.ToDictionary(f => f.Key);

        fields.Keys.ShouldBe(["endpoint", "apiKey", "model"], ignoreOrder: true);
        fields["apiKey"].Kind.ShouldBe(AssistantModelFieldKind.Secret);
        fields["apiKey"].Required.ShouldBe(keyRequired);
        fields["endpoint"].Default.ShouldNotBeNullOrEmpty();
    }
}
