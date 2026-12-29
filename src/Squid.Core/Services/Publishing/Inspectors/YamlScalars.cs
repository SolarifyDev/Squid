using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>One value of a YAML document: the keys that lead to it, whether it sits in a list on the way, and the line it is on (from 1). <see cref="Value"/> is null for an alias (<c>*name</c>), which stands for something written elsewhere.</summary>
internal sealed record YamlScalar(IReadOnlyList<string> Path, bool InList, string Value, int Line)
{
    public bool IsAlias => Value == null;
}

/// <summary>
/// The values of a YAML mapping from a stranger's package, one by one. The text is read as a stream of parser events, never as an object graph: a document nested thousands of
/// levels deep would overflow the stack of a recursive reader, and a stack overflow cannot be caught. Aliases are only reported, never followed, so a small file cannot unfold into a huge one.
/// </summary>
internal static class YamlScalars
{
    public const int MaxDepth = 32;

    public const int MaxEvents = 10_000;

    /// <summary>Yields each value as it is met. Throws <see cref="YamlException"/> or <see cref="YamlLimitException"/>, after the values before it, when the text is not valid, not a mapping, or past a limit.</summary>
    public static IEnumerable<YamlScalar> Walk(string text, string file)
    {
        var parser = new Parser(new StringReader(text));
        var frames = new List<Frame>();
        var events = 0;

        while (parser.MoveNext())
        {
            if (++events > MaxEvents)
                throw new YamlLimitException($"{file} has more than {MaxEvents} YAML events");

            var current = parser.Current;

            if (current is DocumentEnd) yield break;

            if (current is MappingStart or SequenceStart) Open(frames, current is MappingStart, file);
            else if (current is MappingEnd or SequenceEnd) Close(frames);
            else if (current is Scalar or AnchorAlias && frames.Count == 0) throw NotAMapping(file);
            else if (current is Scalar scalar && !TakeKey(frames, scalar.Value)) yield return ValueAt(frames, scalar.Value, scalar.Start);
            else if (current is AnchorAlias alias && !TakeKey(frames, string.Empty)) yield return ValueAt(frames, null, alias.Start);

            if (current is Scalar or AnchorAlias) Advance(frames);
        }
    }

    private static YamlScalar ValueAt(List<Frame> frames, string value, Mark start) => new(frames.Where(f => f.IsMapping).Select(f => f.Key).ToList(), frames.Any(f => !f.IsMapping), value, (int)start.Line);

    private static void Open(List<Frame> frames, bool isMapping, string file)
    {
        if (frames.Count == 0 && !isMapping) throw NotAMapping(file);

        if (frames.Count >= MaxDepth)
            throw new YamlLimitException($"{file} is nested deeper than {MaxDepth} levels");

        frames.Add(new Frame(isMapping));
    }

    private static void Close(List<Frame> frames)
    {
        frames.RemoveAt(frames.Count - 1);

        Advance(frames);
    }

    // A finished value (scalar or nested collection) in a mapping means the next scalar there is a key again.
    private static void Advance(List<Frame> frames)
    {
        if (frames.Count > 0 && frames[^1].IsMapping) frames[^1].ExpectKey = !frames[^1].ExpectKey;
    }

    // The name an alias stands for is not known, so as a key it is an empty one.
    private static bool TakeKey(List<Frame> frames, string key)
    {
        if (!frames[^1].IsMapping || !frames[^1].ExpectKey) return false;

        frames[^1].Key = key;

        return true;
    }

    private static YamlLimitException NotAMapping(string file) => new($"{file} must be a mapping of settings");

    private sealed class Frame(bool isMapping)
    {
        public bool IsMapping { get; } = isMapping;

        public bool ExpectKey { get; set; } = true;

        public string Key { get; set; }
    }
}

internal sealed class YamlLimitException(string message) : Exception(message);
