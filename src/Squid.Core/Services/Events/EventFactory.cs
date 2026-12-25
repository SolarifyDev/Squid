using System.Text.Json;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.Events;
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
        var (userId, username, source) = ResolveActor(currentUser, request, provenance);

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
            EstablishedWith = source.EstablishedWith,
            ApiKeyId = source.ApiKeyId,
            UserAgent = source.UserAgent,
            Origin = source.Origin,
            Occurred = DateTimeOffset.UtcNow
        };
    }

    public static string Serialize(object references) => references is null ? "{}" : JsonSerializer.Serialize(references);

    private static (int? UserId, string Username, RequestProvenance Source) ResolveActor(
        ICurrentUser currentUser, RecordEventRequest request, RequestProvenance provenance)
    {
        if (request.PreferRequestActor && request.ActorUserId is { } actorId)
        {
            // Only the client description belongs to this request independently of its ambient credential.
            var challenge = new RequestProvenance(EventIdentityEstablishedWith.SignInChallenge, null, provenance.UserAgent);
            return (actorId, ActorName(request.ActorUsername), challenge);
        }

        if (currentUser is { IsInternal: false, Id: not null })
            return (currentUser.Id, ActorName(currentUser.Name), provenance);

        if (request.ActorUserId.HasValue)
            return (request.ActorUserId, ActorName(request.ActorUsername), RequestProvenance.Server with { UserAgent = provenance.UserAgent });

        return (null, "system", provenance);
    }

    private static string ActorName(string name) => string.IsNullOrWhiteSpace(name) ? "system" : name;
}
