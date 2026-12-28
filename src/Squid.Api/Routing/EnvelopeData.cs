using System.Net;
using Squid.Message.Response;

namespace Squid.Api.Routing;

/// <summary>What the canonical response rules read off a <see cref="SquidResponse"/>: whether it reports success, and its <c>Data</c>.</summary>
public static class EnvelopeData
{
    public static bool IsSuccess(SquidResponse envelope) => envelope.Code is default(HttpStatusCode) || (int)envelope.Code is >= 200 and < 300;

    public static object Of(SquidResponse envelope) => envelope.GetType().GetProperty(nameof(SquidResponse<object>.Data))?.GetValue(envelope);

    /// <summary>The <c>T</c> of a <see cref="SquidResponse{T}"/> response type; null for an envelope without data.</summary>
    public static Type DataTypeOf(Type responseType)
    {
        for (var type = responseType; type != null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(SquidResponse<>)) return type.GetGenericArguments()[0];
        }

        return null;
    }
}
