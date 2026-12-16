using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Spaces;

namespace Squid.IntegrationTests.Services.Assistant;

/// <summary>
/// Integration tier on the real Postgres schema with the real <c>SpaceService</c>: deleting a space and removing its assistant conversations are one transaction. When the space cannot be deleted (a foreign key
/// holds it) its conversations stay; when the conversations cannot be removed the space stays; when both work both go.
/// </summary>
public class SpaceDeletionAssistantConversationsIntegrationTests : IntegrationTestBase<SpaceDeletionAssistantConversationsIntegrationTests>
{
    private const int Alice = 501;

    public SpaceDeletionAssistantConversationsIntegrationTests() : base("SpaceDeletionAssistant", "squid_it_space_deletion_assistant")
    {
    }

    private Task SqlAsync(string sql, params object[] values) => Run<AssistantDb>(db => db.ExecuteAsync(sql, values, CancellationToken.None));

    private Task<long> CountAsync(string sql, params object[] values) => Run<AssistantDb, long>(async db => (await db.QueryAsync(sql, values, r => r.GetInt64(0), CancellationToken.None)).Single());

    // A space of its own with one conversation, one message and one run in it.
    private async Task<(int SpaceId, Guid ConversationId)> SpaceWithConversationAsync()
    {
        var space = new Space { Name = $"del-{Guid.NewGuid():N}"[..12], Slug = $"del-{Guid.NewGuid():N}"[..12] };

        await Run<ISpaceDataProvider>(p => p.AddAsync(space));

        var conversation = await Run<IAssistantConversationStore, Squid.Message.Models.Assistant.AssistantConversationDto>(s => s.CreateAsync(Alice, space.Id, null, CancellationToken.None));

        await Run<IAssistantConversationStore, object>(async s => await s.SendAsync(conversation.Id, Alice, "a private question", CancellationToken.None));

        return (space.Id, conversation.Id);
    }

    private Task<long> SpacesAsync(int spaceId) => CountAsync("SELECT count(*) FROM space WHERE id = $1", spaceId);

    private Task<long> ConversationRowsAsync(Guid conversationId) => CountAsync("SELECT (SELECT count(*) FROM assistant_conversation WHERE id = $1) + (SELECT count(*) FROM assistant_message WHERE conversation_id = $1) + (SELECT count(*) FROM assistant_run WHERE conversation_id = $1)", conversationId);

    [Fact]
    public async Task DeletingASpace_DeletesItsConversations_WithTheirMessagesAndRuns()
    {
        var (spaceId, conversationId) = await SpaceWithConversationAsync();

        await Run<ISpaceService>(s => s.DeleteAsync(spaceId));

        (await SpacesAsync(spaceId)).ShouldBe(0);
        (await ConversationRowsAsync(conversationId)).ShouldBe(0);
    }

    [Fact]
    public async Task WhenTheSpaceCannotBeDeleted_ItsConversationsAreStillThere()
    {
        var (spaceId, conversationId) = await SpaceWithConversationAsync();

        await SqlAsync("CREATE TABLE IF NOT EXISTS it_space_blocker (space_id integer NOT NULL REFERENCES space (id))");
        await SqlAsync("INSERT INTO it_space_blocker (space_id) VALUES ($1)", spaceId);

        await Should.ThrowAsync<Exception>(() => Run<ISpaceService>(s => s.DeleteAsync(spaceId)));

        (await SpacesAsync(spaceId)).ShouldBe(1);
        (await ConversationRowsAsync(conversationId)).ShouldBe(3, "the conversation, its message and its run");
    }

    [Fact]
    public async Task WhenTheConversationsCannotBeRemoved_TheSpaceIsStillThere()
    {
        var (spaceId, conversationId) = await SpaceWithConversationAsync();

        await SqlAsync("CREATE OR REPLACE FUNCTION it_refuse_conversation_delete() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'it refuses'; END; $$ LANGUAGE plpgsql");
        await SqlAsync("CREATE TRIGGER it_refuse_conversation_delete BEFORE DELETE ON assistant_conversation FOR EACH ROW EXECUTE FUNCTION it_refuse_conversation_delete()");

        try
        {
            await Should.ThrowAsync<Exception>(() => Run<ISpaceService>(s => s.DeleteAsync(spaceId)));

            (await SpacesAsync(spaceId)).ShouldBe(1, "removing the space is rolled back with its conversations");
            (await ConversationRowsAsync(conversationId)).ShouldBe(3);
        }
        finally
        {
            await SqlAsync("DROP TRIGGER IF EXISTS it_refuse_conversation_delete ON assistant_conversation");
        }
    }
}
