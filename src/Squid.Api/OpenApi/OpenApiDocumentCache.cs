using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Writers;
using Swashbuckle.AspNetCore.Swagger;

namespace Squid.Api.OpenApi;

/// <summary>A serialized OpenAPI document and its strong entity tag (the SHA-256 of the bytes).</summary>
public sealed record OpenApiDocumentPayload(byte[] Json, string ETag)
{
    public static OpenApiDocumentPayload From(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);

        return new OpenApiDocumentPayload(bytes, $"\"{WebEncoders.Base64UrlEncode(SHA256.HashData(bytes))}\"");
    }
}

/// <summary>Generates and serializes (terse JSON) each OpenAPI document once per process: the route table, and so the document, cannot change while the host runs.</summary>
public sealed class OpenApiDocumentCache(ISwaggerProvider provider)
{
    private readonly ConcurrentDictionary<string, Lazy<OpenApiDocumentPayload>> _payloads = new(StringComparer.Ordinal);

    public OpenApiDocumentPayload Get(string documentName) => _payloads.GetOrAdd(documentName, name => new Lazy<OpenApiDocumentPayload>(() => Generate(name))).Value;

    private OpenApiDocumentPayload Generate(string documentName) => OpenApiDocumentPayload.From(SerializeTerse(provider.GetSwagger(documentName)));

    private static string SerializeTerse(OpenApiDocument document)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);

        document.SerializeAsV3(new OpenApiJsonWriter(text, new OpenApiJsonWriterSettings { Terse = true }));

        return text.ToString();
    }
}
