using Meshline.Models.Client;
using Meshline.Models.Protocol;
using Meshline.Storage;
using Meshline.Tests.Support;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Meshline.Tests.Components.Messages;

public sealed class SendHistoryTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    const string AcceptedId = "msg_AAECAwQFBgcICQoLDA0ODw";
    const string FailedId = "msg_EBESExQVFhcYGRobHB0eHw";
    const string CanceledId = "msg_ICEiIyQlJicoKSorLC0uLw";

    [Fact]
    public async Task Initialization_limits_terminal_history_without_pruning_pending_work()
    {
        using var time = Clock.Use(new ManualClock());
        await using var fixture = new TestClient();
        await fixture.Database.MigrateAsync();
        var pending = new[] { MessageSendState.Queued, MessageSendState.Submitting, MessageSendState.SubmissionUnknown, MessageSendState.RelayAccepted }
            .ToDictionary(state => Identifiers.CreateMessageId(), state => state);
        await using (var database = fixture.Database.Open())
        {
            database.Messages.Add(History(fixture, AcceptedId));
            database.MessageOutbox.AddRange(
                Record(fixture, AcceptedId, MessageSendState.TargetAccepted, 0),
                Record(fixture, FailedId, MessageSendState.Failed, 10),
                Record(fixture, CanceledId, MessageSendState.Canceled, 10));
            for (var index = 0; index < 999; index++)
            {
                var record = Record(fixture, Identifiers.CreateMessageId(), MessageSendState.Canceled, 100);
                record.IsDirect = index != 0;
                database.MessageOutbox.Add(record);
            }
            foreach (var (id, state) in pending) database.MessageOutbox.Add(Record(fixture, id, state, -100));
            await database.SaveChangesAsync(Token);
        }
        await fixture.InitializeAsync();
        var manager = fixture.Client.MessageManager;
        foreach (var (id, state) in pending)
            Assert.Equal(state == MessageSendState.Submitting ? MessageSendState.SubmissionUnknown : state, (await manager.GetSendStatusAsync(id, Token))!.State);
        await using var history = await manager.GetOutboxAsync(state: MessageSendState.TargetAccepted | MessageSendState.Failed | MessageSendState.Canceled, cancellationToken: Token);
        var retained = await history.ReadNextAsync(1100, Token);
        Assert.Equal(999, retained.Count);
        Assert.Equal(CanceledId, retained[0].Status.MessageId);
        Assert.Equal(CanceledId, retained[0].Message.Body!.Text);
        Assert.Null(await manager.GetSendStatusAsync(Identifiers.CreateMessageId(), Token));
        Assert.Null(await manager.GetSendStatusAsync(AcceptedId, Token));
        Assert.Null(await manager.GetSendStatusAsync(FailedId, Token));
        await using var check = fixture.Database.Open();
        Assert.Equal(1004, await check.MessageOutbox.CountAsync(Token));
    }

    [Fact]
    public async Task Completion_atomically_prunes_by_creation_order_and_retains_only_synchronized_history()
    {
        using var time = Clock.Use(new ManualClock());
        await using var fixture = new TestClient();
        await fixture.InitializeAsync();
        var manager = fixture.Client.MessageManager;
        var old = await manager.SendMessageAsync(fixture.Account.AccountId, new() { Body = new() { ContentType = "text/plain", Text = "completed later" } }, Token);
        await using (var database = fixture.Database.Open())
        {
            database.Messages.Add(History(fixture, AcceptedId));
            database.MessageOutbox.Add(Record(fixture, AcceptedId, MessageSendState.TargetAccepted, 50));
            for (var index = 0; index < 999; index++)
                database.MessageOutbox.Add(Record(fixture, Identifiers.CreateMessageId(), MessageSendState.Canceled, 100));
            await database.SaveChangesAsync(Token);
        }
        var canceled = new List<string>();
        var waiting = manager.WaitForSendStatusAsync(old.MessageId, cancellationToken: Token);
        manager.SendStatusChanged += (_, change) => { if (change.Status.State == MessageSendState.Canceled) canceled.Add(change.Status.MessageId); };
        await using (var database = fixture.Database.Open())
            await database.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_history_cleanup BEFORE DELETE ON MessageOutbox BEGIN SELECT RAISE(ABORT, 'cleanup unavailable'); END", Token);
        await Assert.ThrowsAsync<SqliteException>(() => manager.CancelMessageAsync(old.MessageId, Token));
        Assert.Equal(MessageSendState.Queued, (await manager.GetSendStatusAsync(old.MessageId, Token))!.State);
        Assert.Empty(canceled);
        Assert.False(waiting.IsCompleted);
        await using (var database = fixture.Database.Open())
            await database.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_history_cleanup", Token);
        Assert.True(await manager.CancelMessageAsync(old.MessageId, Token));
        Assert.Equal(MessageSendState.Canceled, (await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token))!.State);
        Assert.Null(await manager.GetSendStatusAsync(old.MessageId, Token));
        Assert.Null(await manager.WaitForSendStatusAsync(old.MessageId, cancellationToken: Token));
        Assert.Equal(MessageSendState.TargetAccepted, (await manager.GetSendStatusAsync(AcceptedId, Token))!.State);
        fixture.Relay.Clock.Advance(TimeSpan.FromSeconds(200));
        var recent = await manager.SendMessageAsync(fixture.Account.AccountId, new() { Body = new() { ContentType = "text/plain", Text = "recent" } }, Token);
        Assert.True(await manager.CancelMessageAsync(recent.MessageId, Token));
        Assert.Equal([old.MessageId, recent.MessageId], canceled);
        Assert.Null(await manager.GetSendStatusAsync(AcceptedId, Token));
        await using (var messages = await manager.GetMessageHistoryAsync(fixture.Account.AccountId, Token))
            Assert.Equal(AcceptedId, Assert.Single(await messages.ReadNextAsync(10, Token)).Key.MessageId);

        await fixture.ReopenAsync();
        Assert.Equal(MessageSendState.Canceled, (await fixture.Client.MessageManager.GetSendStatusAsync(recent.MessageId, Token))!.State);
        await using var check = fixture.Database.Open();
        Assert.Equal(1000, await check.MessageOutbox.CountAsync(Token));
    }

    [Fact]
    public async Task Completed_internal_message_addressed_only_to_another_device_can_be_pruned()
    {
        using var time = Clock.Use(new ManualClock());
        await using var fixture = new TestClient();
        await fixture.InitializeAsync();
        var other = new DeviceSigner(fixture.Account, fixture.Relay.Clock);
        var otherId = other.Certificate.GetDeviceId(TestNetwork.Context);
        var localId = fixture.Client.Device!.GetDeviceId(TestNetwork.Context);
        await fixture.Client.DeviceManager.PublishDeviceStateAsync(fixture.Relay.RelayId,
            [fixture.Client.Device!, other.Certificate], cancellationToken: Token);
        await fixture.Client.MessageManager.SendPayloadAsync(fixture.Account.AccountId,
            new AccountContactSync { Records = [] }, Token, recipientDeviceIds: [otherId]);
        string messageId;
        await using (var database = fixture.Database.Open())
        {
            var sent = await database.MessageOutbox.SingleAsync(Token);
            messageId = sent.MessageId;
            var request = ProtocolModel.FromJson<MessageSendRequest>(sent.RequestJson)!;
            Assert.False(sent.IsDirect);
            Assert.Null(request.SenderBoxes);
            Assert.Equal(otherId, Assert.Single(request.RecipientBoxes).DeviceId);
            Assert.DoesNotContain(request.RecipientBoxes, box => box.DeviceId == localId);
            sent.State = MessageSendState.TargetAccepted;
            sent.AcceptedAt = Clock.UtcNow;
            for (var index = 0; index < 1000; index++)
                database.MessageOutbox.Add(Record(fixture, Identifiers.CreateMessageId(), MessageSendState.Canceled, 1));
            await database.SaveChangesAsync(Token);
        }
        await fixture.ReopenAsync();
        await using var check = fixture.Database.Open();
        Assert.Empty(await check.Messages.ToListAsync(Token));
        Assert.Null(await check.MessageOutbox.FindAsync([messageId], Token));
        Assert.Equal(1000, await check.MessageOutbox.CountAsync(Token));
    }

    [Theory]
    [InlineData(999)]
    [InlineData(1000)]
    public async Task Delayed_local_contact_deletion_does_not_clear_a_later_request_after_pruning(int count)
    {
        using var time = Clock.Use(new ManualClock());
        await using var fixture = new TestClient();
        await fixture.InitializeAsync();
        using var peer = new AccountSigner();
        await ContactSetup.AcceptPeerAsync(fixture, peer, Token);
        fixture.Relay.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.Client.MessageManager.RemoveContactAsync(peer.AccountId, Token);
        MessageSendRequest sent;
        await using (var database = fixture.Database.Open())
        {
            var row = await database.MessageOutbox.SingleAsync(value => value.Recipient == fixture.Account.AccountId && value.CreatedAt == Clock.UtcNow, Token);
            sent = ProtocolModel.FromJson<MessageSendRequest>(row.RequestJson)!;
            row.State = MessageSendState.TargetAccepted;
            row.AcceptedAt = Clock.UtcNow;
            for (int index = 0; index < count; index++)
                database.MessageOutbox.Add(Record(fixture, Identifiers.CreateMessageId(), MessageSendState.Canceled, 1));
            await database.SaveChangesAsync(Token);
        }

        fixture.Relay.Clock.Advance(TimeSpan.FromSeconds(2));
        await fixture.ReopenAsync();
        var manager = fixture.Client.MessageManager;
        var request = await manager.AddContactAsync(peer.AccountId, cancellationToken: Token);
        await using (var database = fixture.Database.Open())
        {
            Assert.Equal(count < 1000, await database.MessageOutbox.AnyAsync(row => row.MessageId == sent.Envelope.MessageId, Token));
            Assert.Equal(request.MessageId, (await database.ContactRequests.SingleAsync(Token)).MessageId);
        }
        fixture.Relay.Handler = (rpc, _) => Task.FromResult(rpc.Method == "message.timeline.sync"
            ? OfflineRelay.Json(new MessageTimelinePage
            {
                Items = long.Parse(RequestQuery.Parse(rpc)["after"]) < 0 ? [new MessageTimelineEntry
                {
                    Sequence = 0, Envelope = sent.Envelope, KeyBox = sent.RecipientBoxes[0],
                    AcceptedAt = sent.Envelope.CreatedAt
                }] : [],
                Certificates = [fixture.Client.Device!],
                HasMore = false
            }) : fixture.Relay.Respond(rpc));

        await manager.SynchronizeAsync(fixture.Relay.RelayId, Token);
        await using var verify = fixture.Database.Open();
        Assert.True(await verify.Messages.AnyAsync(row => row.MessageId == sent.Envelope.MessageId, Token));
        Assert.Equal(ContactRelationshipState.Deleted, (await verify.Contacts.SingleAsync(Token)).State);
        Assert.Equal(request.MessageId, (await verify.ContactRequests.SingleAsync(Token)).MessageId);
    }

    static StoredMessageRecord History(TestClient fixture, string id) => new()
    {
        MessageId = id,
        Sender = fixture.Account.AccountId,
        Recipient = fixture.Account.AccountId,
        SenderDeviceId = "dev_AAAAAAAAAAAAAAAAAAAAAA",
        CreatedAt = Clock.UtcNow,
        IsDirect = true,
        PayloadType = "meshline.message.direct",
        PayloadJson = new DirectMessage { Body = new() { ContentType = "text/plain", Text = "synchronized" } }.ToJson()
    };

    static MessageOutboxRecord Record(TestClient fixture, string id, MessageSendState state, int seconds) => new()
    {
        MessageId = id,
        Recipient = fixture.Account.AccountId,
        CreatedAt = Clock.UtcNow.AddSeconds(seconds),
        IsDirect = true,
        State = state,
        RelayId = fixture.Relay.RelayId,
        RequestJson = "{}",
        PayloadJson = new DirectMessage { Body = new() { ContentType = "text/plain", Text = id } }.ToJson(),
        AcceptedAt = state is MessageSendState.RelayAccepted or MessageSendState.TargetAccepted ? Clock.UtcNow : null,
        NextAttemptAt = Clock.UtcNow
    };
}
