using Squid.Message.Models.Assistant;

namespace Squid.Core.Services.Assistant.Models;

/// <summary>One wire format a model can be spoken to in. Implementations live in <c>Formats/&lt;Name&gt;/</c>; a new format is a new folder, never an edit here.</summary>
public interface IModelClient
{
    /// <summary>The value saved in the settings to say which format is used. Saved settings refer to it: never change it.</summary>
    string Kind { get; }

    AssistantModelFormatDescriptor Describe();

    /// <summary>
    /// Sends one turn and streams the answer: text deltas, each tool call as it completes, then exactly one <see cref="ModelFinished"/>. Throws a
    /// <see cref="Exceptions.ModelCallException"/> subtype for a failed call (on the first <c>MoveNextAsync</c> for a refused request) and honours cancellation.
    /// </summary>
    IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, CancellationToken ct);
}
