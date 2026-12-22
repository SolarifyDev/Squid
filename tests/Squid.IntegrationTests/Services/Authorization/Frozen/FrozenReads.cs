using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Autofac.Core;
using Mediator.Net.Contracts;
using Npgsql;
using Squid.Core.Services.Authorization.Exceptions;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>Sends every read through the whole pipeline and says what came back: which rows, in which order, and the counts beside them.</summary>
public static class FrozenReads
{
    /// <summary>The caller was let through, and the handler needs what only a running server has (Redis, its routes); read over HTTP instead.</summary>
    private const string NeedsTheRunningServer = "let through";

    private static readonly JsonSerializerOptions Json = new() { ReferenceHandler = ReferenceHandler.IgnoreCycles };

    private static readonly Dictionary<Type, Type> ResponseOf = typeof(PermissionDeniedException).Assembly.GetTypes()
        .Where(type => type is { IsClass: true, IsAbstract: false })
        .SelectMany(type => type.GetInterfaces())
        .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>))
        .GroupBy(i => i.GetGenericArguments()[0]).ToDictionary(group => group.Key, group => group.First().GetGenericArguments()[1]);

    private static readonly MethodInfo Request = typeof(FrozenReads).GetMethod(nameof(RequestAsync), BindingFlags.NonPublic | BindingFlags.Static);

    public static IEnumerable<FrozenMessage> All() => FrozenMessages.All().Where(message => typeof(IRequest).IsAssignableFrom(message.Type));

    public static Task<string> ReadAsync(IMediator mediator, FrozenMessage read, CancellationToken ct) => ReadAsync(mediator, read, answer => Describe(answer) is { Length: > 0 } rows ? rows : "answered", ct);

    /// <summary>Everything the read answered, as a client gets it.</summary>
    public static Task<string> ReadInFullAsync(IMediator mediator, FrozenMessage read, CancellationToken ct) => ReadAsync(mediator, read, answer => answer?.ToJsonString() ?? string.Empty, ct);

    private static async Task<string> ReadAsync(IMediator mediator, FrozenMessage read, Func<JsonNode, string> describe, CancellationToken ct)
    {
        try
        {
            var response = await (Task<object>)Request.MakeGenericMethod(read.Type, ResponseOf[read.Type]).Invoke(null, [mediator, read.Create(), ct])!;

            return describe(JsonSerializer.SerializeToNode(response, Json));
        }
        catch (Exception ex) when (!IsTheDatabaseNotAnswering(ex))
        {
            return ex is DependencyResolutionException ? NeedsTheRunningServer : ex.GetType().Name;
        }
    }

    // A database too busy to answer says nothing about access: the test fails with that, instead of recording it as the answer.
    private static bool IsTheDatabaseNotAnswering(Exception ex) => ex is TimeoutException or NpgsqlException { IsTransient: true } || (ex.InnerException != null && IsTheDatabaseNotAnswering(ex.InnerException));

    private static async Task<object> RequestAsync<TRequest, TResponse>(IMediator mediator, TRequest request, CancellationToken ct) where TRequest : IRequest where TResponse : IResponse => await mediator.RequestAsync<TRequest, TResponse>(request, ct);

    // ── What came back ──────────────────────────────────────────────────────────────────────────

    private static string Describe(JsonNode node) => node switch
    {
        JsonObject value => string.Join(" ", value.Select(property => DescribeProperty(property.Key, property.Value)).Where(text => text.Length > 0)),
        JsonArray items => $"[{string.Join(",", items.Select(DescribeItem))}]",
        _ => string.Empty
    };

    private static string DescribeProperty(string name, JsonNode value)
    {
        if (value is JsonArray items) return items.Count == 0 || items.All(item => item is JsonObject || IsNumber(item)) ? $"{name}{Describe(items)}" : string.Empty;
        if (value is JsonObject row) return string.Join(" ", new[] { IdOf(row), Describe(row) }.Where(text => text.Length > 0)) is { Length: > 0 } inner ? $"{name}({inner})" : string.Empty;

        return IsNumber(value) && (name.Contains("Count", StringComparison.Ordinal) || name.Contains("Total", StringComparison.Ordinal)) ? $"{name}={value}" : string.Empty;
    }

    private static string DescribeItem(JsonNode item)
    {
        if (item is not JsonObject row) return item?.ToString() ?? "null";

        var id = IdOf(row);
        var inside = string.Join(" ", row.Where(property => property.Value is not JsonArray { Count: 0 }).Select(property => DescribeProperty(property.Key, property.Value)).Where(text => text.Length > 0));

        return inside.Length == 0 ? id : $"{id}{{{inside}}}";
    }

    private static string IdOf(JsonObject row) => row.FirstOrDefault(property => property.Key.EndsWith("Id", StringComparison.Ordinal)).Value?.ToString() ?? string.Empty;

    private static bool IsNumber(JsonNode value) => value is JsonValue && value.GetValueKind() == JsonValueKind.Number;

    // ── The file ────────────────────────────────────────────────────────────────────────────────

    public static List<string> Lines(List<FrozenMessage> reads, ConcurrentDictionary<string, string[]> seen)
    {
        var callers = FrozenCallers.Readers;
        List<string> lines = ["Each read has a letter per caller, and a line per letter saying what those callers got.", .. callers.Select((caller, i) => $"column {i + 1} : {caller.Name}")];

        for (var row = 0; row < reads.Count; row++)
        {
            var answers = callers.Select(caller => seen[caller.Name][row]).ToList();
            var letters = answers.Distinct().Select((answer, i) => (answer, Letter: (char)('a' + i))).ToDictionary(x => x.answer, x => x.Letter);

            lines.Add($"{reads[row].Name} : {string.Concat(answers.Select(answer => letters[answer]))}");
            lines.AddRange(letters.Select(letter => $"{reads[row].Name} | {letter.Value} : {letter.Key}"));
        }

        return lines;
    }
}
