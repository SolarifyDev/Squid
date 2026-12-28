using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>Between <see cref="PackageFacts"/> and the JSON column that stores them. A null column is a package that was never inspected.</summary>
public static class PackageFactsJson
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new StorableText() } };

    public static string Serialize(PackageFacts facts) => facts == null ? null : JsonSerializer.Serialize(facts, Options);

    public static PackageFacts Deserialize(string json) => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<PackageFacts>(json);

    // A project's text can hold a NUL character, which PostgreSQL refuses in jsonb. It becomes the sign for an unreadable character, as half a surrogate pair does in every JSON writer.
    private sealed class StorableText : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value.Replace('\0', '\uFFFD'));

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

        public override void WriteAsPropertyName(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WritePropertyName(value.Replace('\0', '\uFFFD'));
    }
}
