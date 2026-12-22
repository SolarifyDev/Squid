using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Mediator.Net.Pipeline;
using Squid.Core.Extensions;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.Security;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Response;

namespace Squid.Core.Middlewares.Logging;

public class LoggerSpecification<TContext> : IPipeSpecification<TContext>
    where TContext : IContext<IMessage>
{
    private static readonly JsonSerializerOptions SafeJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 16,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { SecretJson.OmitSecretFields, NotLoggedJson.ReplaceWithSize } }
    };

    private const int LongestLoggedAnswerInBytes = 16 * 1024;

    private readonly ILogger _logger;

    public LoggerSpecification(ILogger logger)
    {
        _logger = logger;
    }

    public bool ShouldExecute(TContext context, CancellationToken cancellationToken)
    {
        return true;
    }

    public Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        _logger.Information("----- Handling message {MessageName} ({@Message})", context.Message.GetGenericTypeName(),
            GetSafeMessage(context.Message));
        return Task.CompletedTask;
    }

    private static object GetSafeMessage(IMessage message)
    {
        if (message is UploadOctopusImportCommand upload)
        {
            return new
            {
                upload.SpaceId,
                upload.FileName,
                upload.ContentType,
                upload.SizeBytes
            };
        }

        if (message is PushBuiltInPackageCommand push)
            return new { push.SpaceId, push.PackageId, push.Version, push.Replace, push.FileName, push.Source, push.DeclaredSizeBytes };

        if (message is ProbeOctopusServerCommand probe)
            return new { probe.SpaceId, ServerHost = OctopusImportServerSourceService.ServerHostOf(probe.ServerUrl), probe.OctopusSpaceId };

        if (message is ConnectOctopusImportCommand connect)
            return new { connect.SpaceId, ServerHost = OctopusImportServerSourceService.ServerHostOf(connect.ServerUrl), connect.OctopusSpaceId };

        if (message is FetchOctopusImportHistoryCommand fetch)
            return new { fetch.SpaceId, fetch.SessionId, ServerHost = OctopusImportServerSourceService.ServerHostOf(fetch.ServerUrl), fetch.OctopusSpaceId };

        return GetSafeValue(message);
    }

    // A one-time upload URL lets anyone holding it store the file it names: the log shows when it expires, never the URL or the curl that carries it.
    // Task log reads are polled (the UI, an agent following a deployment): their lines are already stored, so the log gets counts and cursors, not the lines again.
    // Any other long answer (the dashboard, read again every few seconds) is logged as its size: in full it costs more than the read itself, and Seq drops an event that size.
    private static object GetSafeResult(object result) => result switch
    {
        CreatePackageUploadTicketResponse ticket => new { ticket.Code, ticket.Msg, ticket.Data?.Method, ticket.Data?.ExpiresAt, ticket.Data?.Warning },
        SquidResponse<ServerTaskLogPageDto> page => new { page.Code, Lines = page.Data?.Items?.Count, page.Data?.HasMore, page.Data?.NextAfterSequenceNumber },
        SquidResponse<ServerTaskProgressUpdateDto> wait => new { wait.Code, wait.Data?.State, wait.Data?.IsCompleted, Lines = wait.Data?.NewLines?.Count, wait.Data?.HasMoreLines, wait.Data?.NextSequenceNumber },
        _ => GetSafeValue(result, LongestLoggedAnswerInBytes)
    };

    private static object GetSafeValue(object value, int longestInBytes = int.MaxValue)
    {
        if (value == null)
            return null;

        try
        {
            var written = JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), SafeJsonOptions);

            if (written.Length > longestInBytes) return $"[not logged, {written.Length} bytes]";

            var json = SecretJson.Masked(JsonNode.Parse(written), value.GetType()).ToJsonString();
            var redactedJson = OctopusImportRedaction.RedactJson(json);
            using var document = JsonDocument.Parse(redactedJson);
            return ToLogValue(document.RootElement);
        }
        catch (Exception) when (value is not string)
        {
            return new { Type = value.GetType().FullName };
        }
    }

    private static object ToLogValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject()
                .ToDictionary(property => property.Name, property => ToLogValue(property.Value)),
            JsonValueKind.Array => element.EnumerateArray()
                .Select(ToLogValue)
                .ToList(),
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number when element.TryGetDecimal(out var decimalValue) => decimalValue,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public Task Execute(TContext context, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task AfterExecute(TContext context, CancellationToken cancellationToken)
    {
        _logger.Information("----- Message {MessageName} handled - response: {@Response}",
            context.Message.GetGenericTypeName(), GetSafeResult(context.Result));
        
        return Task.CompletedTask;
    }

    public Task OnException(Exception ex, TContext context)
    {
        ExceptionDispatchInfo.Capture(ex).Throw();
        return Task.CompletedTask;
    }
}
