using System.Text.Json;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Events;

/// <summary>
/// Builds an <see cref="Event"/> row from a <see cref="RecordEventRequest"/>, the acting
/// <see cref="ICurrentUser"/> and the request's <see cref="RequestProvenance"/>. Shared by the two central
/// emission points — <c>EventService.RecordAsync</c> and the SaveChanges document-audit
/// path in <c>SquidDbContext</c> — so provenance + reference serialization stay identical
/// and in one place. Pure and stateless.
/// </summary>
public static class EventFactory
{
    public static Event Build(RecordEventRequest request, ICurrentUser currentUser, RequestProvenance provenance)
    {
        var (userId, username) = ResolveActor(currentUser, request);

        return new Event
        {
            Category = request.Category,
            ReferencesJson = Serialize(request.References),
            SpaceId = request.SpaceId,
            ProjectId = request.ProjectId,
            ReleaseId = request.ReleaseId,
            DeploymentId = request.DeploymentId,
            EnvironmentId = request.EnvironmentId,
            MachineId = request.MachineId,
            ServerTaskId = request.ServerTaskId,
            DocumentId = request.DocumentId,
            UserId = userId,
            Username = username,
            EstablishedWith = provenance.EstablishedWith,
            ApiKeyId = provenance.ApiKeyId,
            UserAgent = provenance.UserAgent,
            Origin = provenance.Origin,
            Occurred = DateTimeOffset.UtcNow
        };
    }

    public static string Serialize(object references) => references is null ? "{}" : JsonSerializer.Serialize(references);

    private static (int? UserId, string Username) ResolveActor(ICurrentUser currentUser, RecordEventRequest request)
    {
        if (request.PreferRequestActor && request.ActorUserId.HasValue)
            return (request.ActorUserId, !string.IsNullOrWhiteSpace(request.ActorUsername) ? request.ActorUsername : "system");

        if (currentUser is { IsInternal: false, Id: not null })
            return (currentUser.Id, !string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Name : "system");

        return (request.ActorUserId, !string.IsNullOrWhiteSpace(request.ActorUsername) ? request.ActorUsername : "system");
    }
}
